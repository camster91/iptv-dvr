# Contributing

Bug reports, fixes and small improvements are welcome. For something bigger, open an issue first so we can agree on it.

## Get it running

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), Node 22 or newer, and ffmpeg.

```sh
cd ui && npm ci && npm run build && cd ..
DVR_STATE_ROOT=/tmp/dvr-dev dotnet run --project src/Dvr.Host
```

In PowerShell, set the folder first with `$env:DVR_STATE_ROOT = "$env:TEMP\dvr-dev"`. Always use a throwaway folder while developing, never the one of a DVR you rely on.

- `src/Dvr.Host`: the DVR itself, the web API and the database.
- `src/Dvr.Core`: rules without files, network or database.
- `ui`: the web pages (React). They are built into `src/Dvr.Host/wwwroot`.
- `tests/Dvr.Tests`: the tests.
- `packaging`: installers and services for each system.

## Check your change

```sh
dotnet run --project tests/Dvr.Tests -c Release
cd ui && npx tsc -b && npx vite build
```

`-- --shard 1/4` runs a quarter of the tests, so you can run four at once. `-- --only name,name` runs a few. `DVR_SQLITE=bundled` makes Windows use the same database library as the other systems.

The scripts next to `tests/Dvr.Tests` try the real program with a made-up provider on this computer. They need Python 3 and say at the top how to run them.

GitHub runs the tests on Windows, macOS and Linux for every pull request.

## Please

- Add a test that fails without your change.
- Keep it working on all three systems. Put anything that isn't on all of them behind `OperatingSystem.IsWindows()` or the like.
- Write text in the app in plain words: say what happened and what to do.
- Never delete someone's recordings without asking. Offer a list and let them choose.
- Never log provider links or tokens. A provider link holds the login.
- No real providers, links, tokens or channel lists in code, tests, issues or screenshots. Use `example.test`.

By contributing you agree that your work is shared under the [GPL-3.0](LICENSE).

## Make a release

1. Push a tag such as `v1.2.0`.
2. GitHub runs the tests, builds every download and the Docker image, and prepares a draft release.
3. Try the downloads and publish the draft.

To build a download yourself: `packaging/build.sh linux-x64 1.2.0`, or `win-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`. After `win-x64`, `packaging/windows/installer.sh 1.2.0` makes the installer.
