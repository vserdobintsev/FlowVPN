// SPDX-License-Identifier: GPL-3.0-only
package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/binary"
	"errors"
	"io"
	"net"
	"net/netip"
	"os"
	"strconv"
	"strings"
	"sync"
	"time"

	"golang.getoutline.org/sdk/transport"
)

const (
	maxSessions       = 256
	handshakeTimeout  = 10 * time.Second
	idleTimeout       = 2 * time.Minute
	streamIdleTimeout = 10 * time.Minute
	maxDatagram       = 16*1024 - 512       // Room for the SDK's salt, tag and SOCKS address.
	maxUDPHeader      = 3 + 1 + 1 + 255 + 2 // RSV/FRAG, ATYP, longest domain and port.
)

var errSocks = errors.New("invalid SOCKS request")

type server struct {
	listener               *net.TCPListener
	out                    outbound
	userHash, passwordHash [32]byte
	ctx                    context.Context
	cancel                 context.CancelFunc
	mu                     sync.Mutex
	clients                map[*net.TCPConn]struct{}
	closed                 bool
	workers                sync.WaitGroup
	done                   chan struct{}
	slots                  chan struct{}
}

func newServer(username, password string, out outbound) (*server, error) {
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		return nil, err
	}
	ctx, cancel := context.WithCancel(context.Background())
	return &server{listener: listener, out: out, userHash: sha256.Sum256([]byte(username)), passwordHash: sha256.Sum256([]byte(password)), ctx: ctx, cancel: cancel, clients: make(map[*net.TCPConn]struct{}), done: make(chan struct{}), slots: make(chan struct{}, maxSessions)}, nil
}

func (s *server) Port() int             { return s.listener.Addr().(*net.TCPAddr).Port }
func (s *server) Done() <-chan struct{} { return s.done }

func (s *server) Serve() error {
	defer func() { s.Close(); s.workers.Wait(); close(s.done) }()
	for {
		client, err := s.listener.AcceptTCP()
		if err != nil {
			if s.ctx.Err() != nil {
				return nil
			}
			return err
		}
		if !client.RemoteAddr().(*net.TCPAddr).IP.Equal(net.IPv4(127, 0, 0, 1)) {
			client.Close()
			continue
		}
		select {
		case s.slots <- struct{}{}:
		default:
			client.Close()
			continue
		}
		s.mu.Lock()
		if s.closed {
			s.mu.Unlock()
			client.Close()
			<-s.slots
			return nil
		}
		s.clients[client] = struct{}{}
		s.workers.Add(1)
		s.mu.Unlock()
		go func() {
			defer s.workers.Done()
			defer func() { client.Close(); s.mu.Lock(); delete(s.clients, client); s.mu.Unlock(); <-s.slots }()
			s.handle(client)
		}()
	}
}

func (s *server) Close() {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.closed {
		return
	}
	s.closed = true
	s.cancel()
	s.listener.Close()
	for client := range s.clients {
		client.Close()
	}
}

func (s *server) handle(client *net.TCPConn) {
	client.SetDeadline(time.Now().Add(handshakeTimeout))
	if !s.authenticate(client) {
		return
	}
	var header [3]byte
	if _, err := io.ReadFull(client, header[:]); err != nil || header[0] != 5 || header[2] != 0 {
		return
	}
	address, err := readAddress(client)
	if err != nil {
		reply(client, 8, 0)
		return
	}
	client.SetDeadline(time.Time{})
	switch header[1] {
	case 1:
		_, port, err := net.SplitHostPort(address)
		if err != nil || port == "0" {
			reply(client, 8, 0)
			return
		}
		upstream, err := s.out.dial(s.ctx, address)
		if err != nil {
			reply(client, 5, 0)
			return
		}
		defer upstream.Close()
		stop := context.AfterFunc(s.ctx, func() { upstream.Close() })
		defer stop()
		if reply(client, 0, 0) != nil {
			return
		}
		relayStream(client, upstream)
	case 3:
		// Clients (including sing-box) may put a destination or 0.0.0.0:0 in
		// UDP ASSOCIATE, not their local UDP endpoint. Determine ownership from
		// Windows instead; never trust/resolve this request address.
		owner, err := tcpClientOwner(client)
		if err != nil {
			reply(client, 2, 0)
			return
		}
		s.serveUDP(client, owner, idleTimeout)
	default:
		reply(client, 7, 0)
	}
}

func (s *server) authenticate(client net.Conn) bool {
	var header [2]byte
	if _, err := io.ReadFull(client, header[:]); err != nil || header[0] != 5 || header[1] == 0 {
		return false
	}
	methods := make([]byte, int(header[1]))
	if _, err := io.ReadFull(client, methods); err != nil {
		return false
	}
	if bytes.IndexByte(methods, 2) < 0 {
		client.Write([]byte{5, 255})
		return false
	}
	if _, err := client.Write([]byte{5, 2}); err != nil {
		return false
	}
	if _, err := io.ReadFull(client, header[:]); err != nil || header[0] != 1 || header[1] == 0 || header[1] > 128 {
		return false
	}
	username := make([]byte, int(header[1]))
	defer clear(username)
	if _, err := io.ReadFull(client, username); err != nil {
		return false
	}
	var length [1]byte
	if _, err := io.ReadFull(client, length[:]); err != nil || length[0] == 0 || length[0] > 128 {
		return false
	}
	password := make([]byte, int(length[0]))
	defer clear(password)
	if _, err := io.ReadFull(client, password); err != nil {
		return false
	}
	userHash := sha256.Sum256(username)
	passwordHash := sha256.Sum256(password)
	valid := subtle.ConstantTimeCompare(userHash[:], s.userHash[:]) & subtle.ConstantTimeCompare(passwordHash[:], s.passwordHash[:])
	status := byte(1)
	if valid == 1 {
		status = 0
	}
	_, err := client.Write([]byte{1, status})
	return valid == 1 && err == nil
}

func reply(writer io.Writer, code byte, port int) error {
	_, err := writer.Write([]byte{5, code, 0, 1, 127, 0, 0, 1, byte(port >> 8), byte(port)})
	return err
}

func readAddress(reader io.Reader) (string, error) {
	var first [1]byte
	if _, err := io.ReadFull(reader, first[:]); err != nil {
		return "", err
	}
	var host string
	switch first[0] {
	case 1, 4:
		size := 4
		if first[0] == 4 {
			size = 16
		}
		body := make([]byte, size)
		if _, err := io.ReadFull(reader, body); err != nil {
			return "", err
		}
		address, ok := netip.AddrFromSlice(body)
		if !ok {
			return "", errSocks
		}
		host = address.String()
	case 3:
		if _, err := io.ReadFull(reader, first[:]); err != nil || first[0] == 0 {
			return "", errSocks
		}
		body := make([]byte, int(first[0]))
		if _, err := io.ReadFull(reader, body); err != nil {
			return "", err
		}
		for _, b := range body {
			if b < 33 || b > 126 || strings.IndexByte("[]:/\\@?#", b) >= 0 {
				return "", errSocks
			}
		}
		host = string(body)
	default:
		return "", errSocks
	}
	var port [2]byte
	if _, err := io.ReadFull(reader, port[:]); err != nil {
		return "", err
	}
	return net.JoinHostPort(host, strconv.Itoa(int(binary.BigEndian.Uint16(port[:])))), nil
}

func relayStream(client *net.TCPConn, upstream transport.StreamConn) {
	relayStreamWithTimeouts(client, upstream, streamIdleTimeout, dialTimeout)
}

// An Outline stream may be midway through decoding an AEAD frame. Interrupt the
// underlying sockets only at the true shared deadline: retrying a timed-out SDK
// Read can discard the already consumed part of the frame.
type relayWatchdog struct {
	mu         sync.Mutex
	timer      *time.Timer
	idle       time.Duration
	until      time.Time
	halfClosed bool
	stopped    bool
}

func watchRelay(idle time.Duration, closeSockets func()) *relayWatchdog {
	w := &relayWatchdog{idle: idle, until: time.Now().Add(idle)}
	w.mu.Lock()
	w.timer = time.AfterFunc(idle, func() {
		w.mu.Lock()
		if w.stopped {
			w.mu.Unlock()
			return
		}
		if remaining := time.Until(w.until); remaining > 0 {
			w.timer.Reset(remaining)
			w.mu.Unlock()
			return
		}
		w.stopped = true
		w.mu.Unlock()
		closeSockets()
	})
	w.mu.Unlock()
	return w
}

func (w *relayWatchdog) stop() {
	w.mu.Lock()
	defer w.mu.Unlock()
	w.stopped = true
	w.timer.Stop()
}

func (w *relayWatchdog) beginWrite(connection interface{ SetWriteDeadline(time.Time) error }) error {
	w.mu.Lock()
	now := time.Now()
	if w.stopped || !now.Before(w.until) {
		w.mu.Unlock()
		return os.ErrDeadlineExceeded
	}
	if !w.halfClosed {
		w.until = now.Add(w.idle)
	}
	w.mu.Unlock()
	return connection.SetWriteDeadline(now.Add(dialTimeout))
}

func (w *relayWatchdog) halfClose(timeout time.Duration) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if !w.stopped && !w.halfClosed {
		w.halfClosed = true
		w.until = time.Now().Add(timeout)
		w.timer.Reset(timeout)
	}
}

func relayStreamWithTimeouts(client *net.TCPConn, upstream transport.StreamConn, idle, halfClose time.Duration) {
	results := make(chan error, 2)
	finish := func() { client.Close(); upstream.Close() }
	watchdog := watchRelay(idle, finish)
	defer watchdog.stop()
	copyOne := func(dst net.Conn, src net.Conn, closeWrite func() error) {
		buffer := make([]byte, 32*1024)
		for {
			n, err := src.Read(buffer)
			if n > 0 {
				if err := watchdog.beginWrite(dst); err != nil {
					results <- err
					return
				}
				if written, writeErr := dst.Write(buffer[:n]); writeErr != nil {
					results <- writeErr
					return
				} else if written != n {
					results <- io.ErrShortWrite
					return
				}
			}
			if err != nil {
				if errors.Is(err, io.EOF) {
					// Start the shared budget at EOF, before an SDK CloseWrite can flush pending bytes.
					watchdog.halfClose(halfClose)
					if err = watchdog.beginWrite(dst); err == nil {
						err = closeWrite()
					}
				}
				results <- err
				return
			}
		}
	}
	go copyOne(upstream, client, upstream.CloseWrite)
	go copyOne(client, upstream, client.CloseWrite)
	if err := <-results; err != nil {
		finish()
	}
	<-results
}

func (s *server) serveUDP(control *net.TCPConn, owner uint32, idle time.Duration) {
	local, err := net.ListenUDP("udp4", &net.UDPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		reply(control, 1, 0)
		return
	}
	defer local.Close()
	ctx, cancel := context.WithTimeout(s.ctx, dialTimeout)
	upstream, err := s.out.packet.ListenPacket(ctx)
	cancel()
	if err != nil {
		reply(control, 1, 0)
		return
	}
	defer upstream.Close()
	stop := context.AfterFunc(s.ctx, func() { local.Close(); upstream.Close(); control.Close() })
	defer stop()
	if reply(control, 0, local.LocalAddr().(*net.UDPAddr).Port) != nil {
		return
	}
	var endpointMu sync.Mutex
	var endpoint netip.AddrPort
	var workers sync.WaitGroup
	finish := func() { local.Close(); upstream.Close(); control.Close() }
	watchdog := watchRelay(idle, finish)
	defer watchdog.stop()
	workers.Add(2)
	go func() {
		defer workers.Done()
		defer finish()
		// One extra byte lets us reject oversized packets even with a full header.
		buffer := make([]byte, maxUDPHeader+maxDatagram+1)
		for {
			n, from, err := local.ReadFromUDPAddrPort(buffer)
			if err != nil {
				return
			}
			if from.Addr() != netip.MustParseAddr("127.0.0.1") || n < 7 || buffer[0] != 0 || buffer[1] != 0 || buffer[2] != 0 {
				continue
			}
			reader := bytes.NewReader(buffer[3:n])
			address, err := readAddress(reader)
			if err != nil || reader.Len() > maxDatagram {
				continue
			}
			_, port, _ := net.SplitHostPort(address)
			if port == "0" {
				continue
			}
			endpointMu.Lock()
			bound := endpoint
			endpointMu.Unlock()
			if bound.IsValid() && from != bound {
				continue
			}
			// Verify every datagram, not just the first: a different process must
			// not inherit relay access by rebinding a released client UDP port.
			if !udpOwnedBy(from, owner) {
				continue
			}
			if !bound.IsValid() {
				endpointMu.Lock()
				endpoint = from
				endpointMu.Unlock()
			}
			destination, err := transport.MakeNetAddr("udp", address)
			if err != nil {
				continue
			}
			if watchdog.beginWrite(upstream) != nil {
				return
			}
			if _, err = upstream.WriteTo(buffer[n-reader.Len():n], destination); err != nil {
				return
			}
		}
	}()
	go func() {
		defer workers.Done()
		defer finish()
		var buffer udpReplyBuffer
		for {
			n, from, err := upstream.ReadFrom(buffer[maxUDPHeader:])
			if err != nil {
				return
			}
			endpointMu.Lock()
			destination := endpoint
			endpointMu.Unlock()
			if !destination.IsValid() || !udpOwnedBy(destination, owner) {
				continue
			}
			packet, err := buffer.packet(from.String(), n)
			if err != nil {
				continue
			}
			if watchdog.beginWrite(local) != nil {
				return
			}
			if _, err = local.WriteToUDPAddrPort(packet, destination); err != nil {
				return
			}
		}
	}()
	var extra [1]byte
	control.Read(extra[:]) // EOF or unexpected control data ends the association.
	finish()
	workers.Wait()
}

// The payload always starts at maxUDPHeader. Prepend the variable-length header
// immediately before it so even a large datagram needs no second payload copy.
type udpReplyBuffer [maxUDPHeader + maxDatagram]byte

func (b *udpReplyBuffer) packet(address string, n int) ([]byte, error) {
	if n < 0 || n > maxDatagram {
		return nil, errSocks
	}
	host, portText, err := net.SplitHostPort(address)
	if err != nil {
		return nil, errSocks
	}
	port, err := strconv.Atoi(portText)
	if err != nil || port < 1 || port > 65535 {
		return nil, errSocks
	}
	var packet []byte
	if ip, err := netip.ParseAddr(host); err == nil {
		raw := ip.AsSlice()
		packet = b[maxUDPHeader-(3+1+len(raw)+2) : maxUDPHeader+n]
		packet[3] = 1
		if ip.Is6() {
			packet[3] = 4
		}
		copy(packet[4:], raw)
	} else {
		if len(host) == 0 || len(host) > 255 {
			return nil, errSocks
		}
		packet = b[maxUDPHeader-(3+2+len(host)+2) : maxUDPHeader+n]
		packet[3], packet[4] = 3, byte(len(host))
		copy(packet[5:], host)
	}
	// A previous, longer address may overlap the reserved bytes and FRAG.
	clear(packet[:3])
	binary.BigEndian.PutUint16(b[maxUDPHeader-2:maxUDPHeader], uint16(port))
	return packet, nil
}
