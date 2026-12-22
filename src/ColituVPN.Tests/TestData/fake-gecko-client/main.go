// A stand-in for gecko-client that misbehaves on request (FAKE_GECKO_MODE), for
// ColituGeckoProcessTests. Build: go build -o fake.exe main.go, then set
// COLITU_FAKE_GECKO to its path. It opens no socket and talks to nobody.
package main

import (
	"bufio"
	"fmt"
	"os"
	"strings"
	"time"
)

func say(s string) { fmt.Fprintln(os.Stderr, "gecko-client: "+s) }

func main() {
	mode := os.Getenv("FAKE_GECKO_MODE")
	if mode == "deaf" {
		time.Sleep(time.Minute)
	}
	in := bufio.NewReaderSize(os.Stdin, 1<<20)
	first, _ := in.ReadString('\n')
	if !strings.Contains(first, `"socks_user"`) {
		os.Exit(3)
	}
	if mode == "dies-first" {
		os.Exit(2)
	}
	if mode == "garbage" {
		say("event {not json")
		say(`event {"event":"memory","memory":"text"}`)
		fmt.Fprintln(os.Stderr, "secret "+first)
	}
	say("SOCKS5 on 127.0.0.1:1")
	say(`event {"event":"session","bootstrap":false}`)
	if mode == "dies-later" {
		time.Sleep(300 * time.Millisecond)
		os.Exit(1)
	}
	for {
		if _, err := in.ReadString('\n'); err != nil {
			break
		}
	}
	if mode == "hangs-at-stop" {
		time.Sleep(time.Minute)
	}
	time.Sleep(200 * time.Millisecond)
	say(`event {"event":"skin_revs","revs":{"prod-tls":7}}`)
	say(`event {"event":"memory","memory":{"mark":"written at stop"}}`)
}
