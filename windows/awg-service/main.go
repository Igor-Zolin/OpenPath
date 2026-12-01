// OpenPath's SCM entry point for the upstream AmneziaWG tunnel service.
package main

import (
	"os"
	"path/filepath"

	"github.com/amnezia-vpn/amneziawg-windows/v3/conf"
	"github.com/amnezia-vpn/amneziawg-windows/v3/tunnel"
)

func main() {
	if len(os.Args) != 2 || !filepath.IsAbs(os.Args[1]) {
		os.Exit(2)
	}
	conf.PresetRootDirectory(filepath.Dir(os.Args[1]))
	if err := tunnel.Run(os.Args[1]); err != nil {
		os.Exit(1)
	}
}
