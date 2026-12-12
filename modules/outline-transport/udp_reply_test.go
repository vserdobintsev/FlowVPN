// SPDX-License-Identifier: GPL-3.0-only
package main

import (
	"bytes"
	"net"
	"net/netip"
	"strconv"
	"strings"
	"testing"
)

// Keep the former standalone encoder as an independent reference for the
// client's requests and comparison with the in-place server replies.
func encodeAddress(address string) ([]byte, error) {
	host, portText, err := net.SplitHostPort(address)
	if err != nil {
		return nil, errSocks
	}
	port, err := strconv.Atoi(portText)
	if err != nil || port < 1 || port > 65535 {
		return nil, errSocks
	}
	var result []byte
	if ip, err := netip.ParseAddr(host); err == nil {
		if ip.Is4() {
			result = append([]byte{1}, ip.AsSlice()...)
		} else {
			result = append([]byte{4}, ip.AsSlice()...)
		}
	} else {
		if len(host) == 0 || len(host) > 255 {
			return nil, errSocks
		}
		result = append([]byte{3, byte(len(host))}, host...)
	}
	return append(result, byte(port>>8), byte(port)), nil
}

func TestUDPReplyBufferReuse(t *testing.T) {
	var buffer udpReplyBuffer
	for i := range buffer {
		buffer[i] = 0xff
	}
	for _, address := range []string{
		strings.Repeat("x", 255) + ":65535",
		"192.0.2.1:1",
		"[2001:db8::1]:443",
		"a:53",
		"[::ffff:192.0.2.1]:5353",
		"echo.invalid:8080",
	} {
		header, err := encodeAddress(address)
		if err != nil {
			t.Fatal(err)
		}
		for _, size := range []int{maxDatagram, 1, 0, 1450} {
			body := bytes.Repeat([]byte{byte(size)}, size)
			copy(buffer[maxUDPHeader:], body)
			packet, err := buffer.packet(address, size)
			want := append(append([]byte{0, 0, 0}, header...), body...)
			if err != nil || !bytes.Equal(packet, want) {
				t.Fatalf("invalid reply for %s with %d bytes: %v", address, size, err)
			}
			if size > 0 && &packet[3+len(header)] != &buffer[maxUDPHeader] {
				t.Fatal("UDP reply copied the payload")
			}
		}
	}
	for _, address := range []string{"", ":80", "a:0", "a:65536", "a:bad", strings.Repeat("x", 256) + ":53"} {
		if _, err := buffer.packet(address, 1); err == nil {
			t.Fatalf("accepted malformed address %q", address)
		}
	}
	for _, n := range []int{-1, maxDatagram + 1} {
		if _, err := buffer.packet("127.0.0.1:1", n); err == nil {
			t.Fatalf("accepted payload size %d", n)
		}
	}
}

func BenchmarkUDPReply(b *testing.B) {
	for _, size := range []int{128, 1450, maxDatagram} {
		b.Run(strconv.Itoa(size), func(b *testing.B) {
			var buffer udpReplyBuffer
			b.ReportAllocs()
			for b.Loop() {
				if _, err := buffer.packet("192.0.2.1:53", size); err != nil {
					b.Fatal(err)
				}
			}
		})
	}
}
