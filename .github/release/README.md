# Releasing Reflex

Run **Actions → Release Reflex → Run workflow** for a build-only run. It uses version 0.0.0 and retains artifacts for seven days. Pushing a stable version tag such as `v1.2.3` builds the same targets and creates a **draft** GitHub release with SHA-256 checksums. Review the assets and notes before publishing. Existing releases are never overwritten.

Each platform runs the managed checks and launches its NativeAOT binary. Unix runners also run the discovery and holdout suites. The Python harness expects graceful SIGTERM shutdown, so Windows runs the command-line smoke test only after the managed suite.

Linux x64 and ARM64 produce Debian and RPM packages plus portable tarballs. macOS Intel and Apple Silicon produce tarballs. Windows x64 produces a ZIP. These are unsigned builds. The Linux packages install the CLI under `/opt/reflex-proxy` with a launcher in `/usr/bin`. They do not configure or start a service.

[DotnetPackaging](https://github.com/SuperJMN/DotnetPackaging) builds the Linux packages from the tested staging directory. The .NET 10 file-based build helper uses the library API for maintainer metadata. Its build-only dependencies stay outside Reflex. The packaging helper references ImageSharp 3.2.1 to supersede the transitive 3.1.12 version. Follow [Six Labors licensing guidance](https://sixlabors.com/pricing/) for your build environment. The Release build of the proxy does not use ImageSharp.

To exercise the packaging step on a Linux ARM64 host with the .NET 10 SDK, NativeAOT prerequisites, RPM tools, dpkg and cpio, run these commands in a clean checkout. Substitute `linux-x64` on x64.

```bash
rid=linux-arm64
dotnet publish src/Reflex.Proxy -c Release -r "$rid" -o native
mkdir stage dist
cp native/reflex-proxy native/LICENSE SECURITY.md stage/
prefix="$PWD/dist/reflex-0.0.0-$rid"
dotnet run --file .github/release/PackageLinux.cs -- "$PWD/stage" "$prefix" 0.0.0
bash .github/release/check-linux.sh "$prefix" 0.0.0 "$rid"
```
