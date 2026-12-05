# Contributing to Leyline

Thanks for wanting to help. Bug reports, ideas and pull requests are all welcome.

## Reporting a bug

Open an issue with the **Bug report** template. The most useful things to include:

- Your Windows version (Settings → System → About) and Leyline's version
- What you did, what you expected, and what happened instead
- Leyline's log, `%APPDATA%\Leyline\driver.log`: the lines from around the time it happened

Security problems are different: please don't open an issue for them. See [SECURITY.md](SECURITY.md).

## Suggesting a feature

Open an issue with the **Feature request** template and describe what you are trying to do, not only the feature. Knowing the setup (streaming, voice chat, recording, which apps) helps find the right shape for it.

## Building

You need Windows 10 (2004 or later) or Windows 11, the .NET 10 SDK, and usbip-win2 installed for the virtual sound card.

```powershell
dotnet build src/Leyline/Leyline.csproj -c Debug -p:Platform=x64
```

The README's **Building** section covers the installer, the bundled usbip-win2 setup and the sound card test harness.

## Pull requests

1. Fork the repository and create a branch from `main`.
2. Keep each pull request to one change: a fix, a feature or a cleanup, not all three.
3. Build it, then try the change in the running app: audio changes need listening to, not only building.
4. Fill in the pull request template: what changed, why, and how you tested it.

Every pull request is built by GitHub Actions, and it is merged once the build passes and it has been reviewed.

### Code style

- Follow the style of the code around your change.
- Comments explain *why* something is done, and are written for someone reading the code for the first time.
- Text people see in the app is short and plain: say what is happening and what to do, without jargon.
- Audio code runs on real-time threads: no locks that can wait, no allocations, and no Windows calls that can block in the audio path. Blocking calls stay off the UI thread too.

## License

Leyline is licensed under the [GNU General Public License v3.0](LICENSE). By contributing, you agree that your contribution is licensed under the same terms.
