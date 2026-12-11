// SPDX-License-Identifier: GPL-3.0-only
package main

import (
	"bytes"
	"io"
	"net"
	"testing"
	"time"

	"golang.getoutline.org/sdk/transport"
	"golang.getoutline.org/sdk/transport/shadowsocks"
)

func tcpPair(t testing.TB) (*net.TCPConn, *net.TCPConn) {
	t.Helper()
	listener, err := net.ListenTCP("tcp4", &net.TCPAddr{IP: net.IPv4(127, 0, 0, 1)})
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	client, err := net.DialTCP("tcp4", nil, listener.Addr().(*net.TCPAddr))
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { client.Close() })
	server, err := listener.AcceptTCP()
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { server.Close() })
	return client, server
}

func TestHalfCloseDeadlineSurvivesResponseChunks(t *testing.T) {
	client, relayClient := tcpPair(t)
	relayUpstream, upstream := tcpPair(t)
	done := make(chan struct{})
	go func() {
		relayStreamWithTimeouts(relayClient, relayUpstream, 2*time.Second, 200*time.Millisecond)
		close(done)
	}()
	client.SetDeadline(time.Now().Add(time.Second))
	upstream.SetDeadline(time.Now().Add(time.Second))
	if err := client.CloseWrite(); err != nil {
		t.Fatal(err)
	}
	var buffer [1]byte
	if _, err := upstream.Read(buffer[:]); err != io.EOF {
		t.Fatalf("half-close not forwarded: %v", err)
	}
	// Response chunks after EOF must not renew the relay's absolute half-close budget.
	for range 2 {
		time.Sleep(50 * time.Millisecond)
		if _, err := upstream.Write([]byte{42}); err != nil {
			t.Fatal(err)
		}
		if _, err := io.ReadFull(client, buffer[:]); err != nil {
			t.Fatal(err)
		}
	}
	select {
	case <-done:
	case <-time.After(700 * time.Millisecond):
		t.Fatal("response data replaced the absolute half-close deadline with the idle timeout")
	}
}

func TestSplitShadowsocksFrameSurvivesActiveUpload(t *testing.T) {
	key, err := shadowsocks.NewEncryptionKey("chacha20-ietf-poly1305", "local-test")
	if err != nil {
		t.Fatal(err)
	}
	client, relayClient := tcpPair(t)
	wire, peer := tcpPair(t)
	upstream := transport.WrapConn(wire, shadowsocks.NewReader(wire, key), shadowsocks.NewWriter(wire, key))
	const idle = 250 * time.Millisecond
	go relayStreamWithTimeouts(relayClient, upstream, idle, time.Second)
	client.SetDeadline(time.Now().Add(3 * time.Second))
	peer.SetDeadline(time.Now().Add(3 * time.Second))

	payload := []byte("fragmented response")
	var encrypted bytes.Buffer
	if _, err := shadowsocks.NewWriter(&encrypted, key).Write(payload); err != nil {
		t.Fatal(err)
	}
	frame := encrypted.Bytes()
	if _, err := peer.Write(frame[:len(frame)-1]); err != nil {
		t.Fatal(err)
	}
	// Keep the other direction busy while the SDK waits inside a single AEAD frame.
	reader := shadowsocks.NewReader(peer, key)
	var ack [1]byte
	for end := time.Now().Add(2 * idle); time.Now().Before(end); {
		if _, err := client.Write([]byte{42}); err != nil {
			t.Fatal(err)
		}
		if _, err := io.ReadFull(reader, ack[:]); err != nil {
			t.Fatal(err)
		}
		time.Sleep(idle / 8)
	}
	if _, err := peer.Write(frame[len(frame)-1:]); err != nil {
		t.Fatal(err)
	}
	got := make([]byte, len(payload))
	if _, err := io.ReadFull(client, got); err != nil || !bytes.Equal(got, payload) {
		t.Fatalf("split response did not arrive intact: %q, %v", got, err)
	}
}

func TestOneWayTransferAndIdleShutdown(t *testing.T) {
	for _, direction := range []string{"upstream", "downstream"} {
		t.Run(direction, func(t *testing.T) {
			client, relayClient := tcpPair(t)
			relayUpstream, upstream := tcpPair(t)
			const idle = 240 * time.Millisecond
			done := make(chan struct{})
			go func() {
				relayStreamWithTimeouts(relayClient, relayUpstream, idle, time.Second)
				close(done)
			}()
			sender, receiver := client, upstream
			if direction == "downstream" {
				sender, receiver = upstream, client
			}
			receiver.SetReadDeadline(time.Now().Add(3 * time.Second))
			var buf [1]byte
			for end := time.Now().Add(2 * idle); time.Now().Before(end); {
				if _, err := sender.Write([]byte{42}); err != nil {
					t.Fatal(err)
				}
				if _, err := io.ReadFull(receiver, buf[:]); err != nil {
					t.Fatal(err)
				}
				time.Sleep(idle / 8)
			}
			select {
			case <-done:
			case <-time.After(3 * idle):
				t.Fatal("inactive relay did not close")
			}
		})
	}
}
