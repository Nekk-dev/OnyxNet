# Building, installing, signing and releasing

## Build

```
dotnet build OnyxNet.slnx -c Release
dotnet test  OnyxNet.slnx -c Release
dotnet publish src/OnyxNet.App/OnyxNet.App.csproj -c Release -r win-x64 --self-contained true -o publish-standalone
```

CI (`.github/workflows/ci.yml`) does this on a Windows runner and uploads these artifacts: `onyxnet-win-x64-standalone` (no .NET install needed), `onyxnet-win-x64` (needs the .NET 10 desktop runtime), `onyxnet-installer`, `ui-selftest-screenshots`, `test-results`.

## Installer

`installer/OnyxNet.iss` is an [Inno Setup 6](https://jrsoftware.org/isinfo.php) script. CI installs Inno Setup with Chocolatey and runs:

```
ISCC.exe installer\OnyxNet.iss /DAppVersion=1.0.0 /DSourceDir=..\publish-standalone
```

Output: `installer-output\OnyxNet-Setup-1.0.0.exe`. It installs for the current user by default (no administrator rights; the user can choose all users), adds a Start menu entry and an optional desktop shortcut, and an uninstaller. User data in `%LOCALAPPDATA%\ONYX\OnyxNet` is left in place on uninstall. CI performs a silent install and uninstall as a smoke test.

## Code signing

Releases are **not signed** until a code-signing certificate is available. A certificate must be bought from a certificate authority (OV or EV) and belongs to its owner, so it cannot be created by the build. To sign:

1. Export the certificate as `.pfx`.
2. Add repository secrets `ONYXNET_SIGN_PFX_BASE64` (the file, base64 encoded: `[Convert]::ToBase64String([IO.File]::ReadAllBytes("cert.pfx"))`) and `ONYXNET_SIGN_PFX_PASSWORD`.
3. CI then runs `scripts/sign.ps1`, which signs `OnyxNet.exe` and the installer with SHA-256 and a timestamp and verifies the signatures. Without the secrets the script does nothing.

Locally: `pwsh scripts/sign.ps1 -Path publish-standalone\OnyxNet.exe, installer-output\OnyxNet-Setup-1.0.0.exe` with the two environment variables set.

Even a signed new program may show SmartScreen warnings until it has built reputation; an EV certificate avoids this.

## Release checklist

1. All CI jobs green, including the self-test annotations (`selftest`) and installer annotations (`installer`).
2. Update the version in `Directory.Build.props` and the `/DAppVersion` in CI.
3. Merge to `main`, tag `vX.Y.Z`.
4. Download the `onyxnet-installer` and `onyxnet-win-x64-standalone` artifacts from the tagged run, sign them if you have a certificate (the CI run signs automatically when the secrets exist), and attach them to a GitHub release (`gh release create vX.Y.Z <files>`).
5. Test the installer on a clean Windows machine: install, start, check the status bar says the engine is running, open every page, uninstall.
