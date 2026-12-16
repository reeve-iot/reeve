# Third-party notices

The media plane image runs two programs that Reeve does not build, each unchanged from its upstream release:

| Program | Version | Licence | Licence text in the image |
| --- | --- | --- | --- |
| [MediaMTX](https://github.com/bluenviron/mediamtx) | 1.22.1 | MIT | `/usr/share/licenses/mediamtx/LICENSE` |
| [go2rtc](https://github.com/AlexxIT/go2rtc) | 1.10.0 | MIT | below |

The image is built on the go2rtc image, which also carries a Python interpreter under `/usr/local`; its licence is in
`/usr/local/lib/python3.13/LICENSE.txt`. The operating system packages, with their licences and the written offer for
their source code, are listed in `/usr/share/doc/reeve/OS-PACKAGES.md`.

## go2rtc

```text
MIT License

Copyright (c) 2022 Alexey Khit

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```
