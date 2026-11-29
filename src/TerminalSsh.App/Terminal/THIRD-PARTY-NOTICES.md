# Bundled terminal dependencies

All terminal scripts and styles are shipped locally. No network requests or CDN access are required to display a terminal.

| Package | Pinned version | License | Upstream |
| --- | --- | --- | --- |
| @xterm/xterm | 6.0.0 | MIT | https://github.com/xtermjs/xterm.js |
| @xterm/addon-fit | 0.11.0 | MIT | https://github.com/xtermjs/xterm.js |

Original package licenses are included in `vendor/xterm.LICENSE` and `vendor/addon-fit.LICENSE`.

The distributions were obtained from these versioned npm package archives:

- https://registry.npmjs.org/@xterm/xterm/-/xterm-6.0.0.tgz
- https://registry.npmjs.org/@xterm/addon-fit/-/addon-fit-0.11.0.tgz

`terminal.js` handles only terminal rendering, sizing and input. SSH transport, trust decisions, secrets and reconnection are owned by the native application. Terminal output is accepted as bytes, preserving UTF-8 sequences split between network reads. Clipboard writes require the explicit copy shortcut; remote terminal output cannot directly write the native clipboard.
