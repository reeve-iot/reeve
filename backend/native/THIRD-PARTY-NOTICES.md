# Third-party notices of the native plugin files

`libreeve.so.1` contains the .NET runtime and .NET packages that this image also carries. Their licences and notices are
in `/usr/share/dotnet/LICENSE.txt`, `/usr/share/dotnet/ThirdPartyNotices.txt` and `/app/THIRD-PARTY-NOTICES.md`.

`reeve-launch` is linked statically with the GNU C Library @GLIBC_VERSION@, which is licensed under the GNU LGPL 2.1 or
later. Its licence is in `/usr/share/doc/reeve/OS-PACKAGES.md`, and the written offer for source code there covers this
version too. The source code of `reeve-launch` is `backend/native/launch/launch.c` in
https://github.com/reeve-iot/reeve, so it can be linked with another version of the library.
