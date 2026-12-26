# IPTV DVR

Records TV from your own IPTV subscription and puts the finished shows in Plex, Jellyfin or Emby.

It runs in the background on Windows, macOS, Linux or Docker, and you use it in your browser, much like Sonarr or Radarr. It is meant for what you can't get through Sonarr: daytime and court shows, local news, sports and reality. You bring the subscription: a playlist (M3U) link and a TV guide (XMLTV) link from your provider. The app comes without channels, links or accounts.

<!-- Screenshots: put guide.png, recordings.png and settings.png in .github/images and remove these comment marks.
![TV guide](.github/images/guide.png)
![Recordings](.github/images/recordings.png)
![Settings](.github/images/settings.png)
-->
*Screenshots are on their way.*

## What it does

- **Record** one show from the guide, or follow a series and get every new episode, but not the ones you already have. Your favourite series go first when too much is on at once, and when you press Record you can choose which show gives way. Recordings start a minute early and stop three minutes late, and go on when the guide says a show runs late.
- **Keeps going** when a feed drops: it tries again, switches to another feed of the same channel, and joins the pieces. If a recording still fails, it books the next airing of the same episode, also on the West or +1 version of the channel.
- **Fills your library**: finished recordings are named and sorted the way Plex, Jellyfin and Emby expect. They can also watch live channels through it.
- **Looks after itself**: it plays a bit of every finished recording and records it again if it won't play, keeps the TV guide it has when a new one comes in empty, starts again after a crash and goes on with the recording, and puts back last night's copy if its database gets damaged. Heavy work waits until nothing is recording.
- **Tells you**: the page "Is everything OK?" and the History page show what went wrong and what fixed itself. Alerts can go to Telegram, Discord or any web address, with one line every morning that says whether all is well.
- **Watches your limits**: it never opens more streams than your provider allows, and warns you when bookings overlap.
- **Optional extras**: cut out commercials or mark them as chapters (with Comskip), backup providers and guides, and record what Sonarr is missing.

## Install

Get the download for your system from the Releases page. Then open <http://localhost:18743>.

### Windows 10 and 11

Run `iptv-dvr-…-win-x64-setup.exe`. It installs for you only, needs no administrator rights and includes ffmpeg. Leave "Start the DVR when I sign in" on, and keep the computer awake when something should be recorded.

The installer isn't signed, so Windows may warn you about an unknown publisher.

Would you rather have a Windows service that records without anyone signed in? Unpack the `.zip` where it can stay, open PowerShell as administrator in that folder and run `powershell -ExecutionPolicy Bypass -File .\Install-Service.ps1`. Use either the installer or the service, not both.

### Linux

Needs systemd, ffmpeg and ICU. On Debian and Ubuntu the script installs the last two for you. On other systems install `ffmpeg` and `libicu` (or `icu`) first.

```sh
tar xzf iptv-dvr-*-linux-x64.tar.gz
cd iptv-dvr
sudo ./install.sh
```

The `linux-arm64` download is for a Raspberry Pi 4 or 5 with a 64-bit system. Not for Alpine; use Docker there.

### macOS

Needs [Homebrew](https://brew.sh) for ffmpeg. `osx-arm64` is for Apple silicon, `osx-x64` for Intel.

```sh
brew install ffmpeg
tar xzf iptv-dvr-*-osx-arm64.tar.gz
cd iptv-dvr
./install.sh
```

The app isn't signed by Apple. The install script clears the mark that would stop it from opening.

### Docker

Take [`compose.yaml`](compose.yaml), fill in the image name, your user and your time zone, and run `docker compose up -d`. ffmpeg and Comskip are included. The setup code for your first visit is in `docker compose logs`.

## First setup

1. Open <http://localhost:18743> and choose a username and password. On another device you also need the setup code from the log.
2. In **Settings**, TV provider, enter the server, username and password from your provider, or paste its playlist and TV guide links.
3. Under **DVR settings**, choose the recording folder and how many streams your provider allows at once. It starts at 1. Save, and restart the DVR when it asks.
4. Under **Recording space**, accept the suggested amount or choose your own.
5. Open the **Guide**, pick a show and press Record. The Home page shows which of these steps are left.

Does your provider only have links that start with `http`? They are refused until you allow them under DVR settings, TV provider. Such links aren't encrypted, so others on the way can read your provider login.

### From another device

The DVR only answers the computer it runs on until you turn on **Open the DVR from other devices at home** (DVR settings, This DVR). For a Linux computer without a screen, turn it on before the first visit:

```sh
sudo systemctl edit iptv-dvr       # add these two lines, then save:
                                   #   [Service]
                                   #   Environment=Dvr__AllowOtherDevices=true
sudo systemctl restart iptv-dvr
journalctl -u iptv-dvr | grep "Setup code"
```

Then open `http://<address of that computer>:18743`. If a firewall is on, let this port through for your home network. Don't forward it on your router: the DVR refuses visitors who come in from the internet that way.

### Away from home

The easiest safe way is [Tailscale](https://tailscale.com), a free private network between your own devices.

1. Install Tailscale on the DVR's computer and on your phone or laptop, and sign in to the same account on both.
2. On the DVR's computer, run `tailscale serve --bg 18743`. It shows an address such as `https://my-pc.tail1234.ts.net`.
3. Enter that address in DVR settings, This DVR, **Address for use away from home**. Save, and restart the DVR.
4. Open the address on your phone. You sign in with your DVR account.

Use `serve`, not `funnel`: `funnel` shows your sign-in page to the whole internet. A Cloudflare tunnel works too; put Cloudflare Access in front of it.

### Password

Change it in Settings, Password. That signs out your other devices. Forgot it? Press **Forgot your password?** on the sign-in page. The DVR writes a code into the file `password-reset.txt` in its data folder, and with that code you choose a new password.

## Plex, Jellyfin and Emby

**Recordings in your library**

1. In DVR settings, *Plex, Jellyfin or Emby*, choose a **Library folder**. Not the recording folder itself, and not a folder inside it.
2. In Plex, Jellyfin or Emby, add that folder to a library of the type *TV shows* (*Shows* in Jellyfin).
3. For Jellyfin or Emby, make an API key in its dashboard and enter it with the address of the server. The DVR then says when there is a new recording.
4. For Plex, the DVR needs a Plex token to do the same. It finds the token by itself when Plex runs on the same computer; otherwise [look it up](https://support.plex.tv/articles/204059436-finding-an-authentication-token-x-plex-token/) and paste it.

If Plex runs on another device or in Docker, it may know the folder by another path. Fill that in under **What Plex calls that folder**.

If another program moves the shows from the library folder to their final place, add that final folder to the Plex library instead and fill it in under **Folder your shows end up in**.

**Live TV** (Plex may ask for a Plex Pass, Emby for Emby Premiere)

1. In DVR settings, *Plex, Jellyfin or Emby*, set **Port for live TV**, for example to 18747, and restart the DVR.
2. In Plex, open *Live TV & DVR*, add a device and enter `localhost:18747`, or the address of the DVR. In Jellyfin or Emby, open *Live TV* in the dashboard, add a tuner of the type HDHomeRun and enter `http://localhost:18747`.
3. For the guide, choose XMLTV and enter `http://localhost:18747/guide.xml`.

In Docker, also open that port in `compose.yaml`. Anyone in your home network can watch through this port, because these programs can't sign in to it.

## Commercials

Turn on **Cut out commercials** in DVR settings, Recording. This needs [Comskip](https://github.com/erikkaashoek/Comskip), which is included in the Docker image. On Ubuntu, `sudo apt install comskip`. On Windows, download it from [its maker](https://www.kaashoek.com/comskip/) and put `comskip.exe` in a folder `tools\comskip` inside the DVR's data folder. The original recording is kept until the copy has been checked.

The DVR gets better at this as it records: it remembers adverts it has heard in the breaks of three recordings, how long a show usually is, and what works on each channel. No AI is involved.

If a recording would lose much more or much less than is usual, nothing is cut and the breaks only become chapters. A copy is also played in six places first; one that won't play is thrown away and the full recording stays.

Would you rather keep the whole recording? Then also turn on **Mark ads instead of cutting them out**, in Settings under *What the DVR does on its own*. Every ad break becomes a chapter that you can skip in Plex, Jellyfin or Emby.

## Where things are

| | Settings, account and log | Recordings, until you choose a folder |
|---|---|---|
| Windows | `C:\ProgramData\IPTV-DVR` | `Videos\DVR Recordings` |
| Windows service | `C:\ProgramData\IPTV-DVR-Service` | `C:\Users\Public\Videos\DVR Recordings` |
| Linux | `/var/lib/iptv-dvr` | `/srv/iptv-dvr` |
| macOS | `~/Library/Application Support/IPTV-DVR` | `~/Movies/DVR Recordings` |
| Docker | `/config` | `/media/recordings` |

Your provider links are stored encrypted. On Windows only the same Windows user can read them, so they don't survive a move to another computer.

Every setting can also be given as an environment variable, such as `Dvr__MaxConcurrentIngests=2`. It then can't be changed in the browser. `DVR_STATE_ROOT` moves the data folder.

**Remove** the DVR through Windows Settings, or with `uninstall.sh`. Recordings and settings stay.

## Update

The DVR looks once a day whether there is a newer version, and shows it under *Is everything OK?* and in Settings, Updates. It only asks GitHub for the newest version number and sends nothing about you. You can turn that off in DVR settings, This DVR.

- **Windows, installed with the installer or started from the zip**: press **Update to version …**. The DVR downloads and checks it, stops for a minute or two and starts again. It waits for recordings: the button refuses while something records or starts within 15 minutes. If the new version doesn't work on your computer, the DVR goes back to the old one by itself, with the database from just before. You can also run the new installer.
- **Windows service**: in PowerShell as administrator, run `Remove-Service.ps1` in the DVR's folder, unpack the new version over it and run `Install-Service.ps1` again.
- **Linux and macOS**: unpack the new version and run its `install.sh` as you did the first time.
- **Docker**: `docker compose pull`, then `docker compose up -d`.

The first start of a new version keeps a copy of the database from just before in `backups/update` in the data folder. To go back by hand, stop the DVR, install the old version again, delete `dvr.sqlite3-wal` and `dvr.sqlite3-shm` if they are there, and put that copy in place of `dvr.sqlite3`.

## Back up and restore

In Settings, *Backups*, **Back up now** saves your settings, bookings and series with one click, and **Restore** puts them back. Choose a backup folder on another drive and it also happens every night. Recordings aren't included.

## When something goes wrong

- **Is everything OK?** in the app shows what needs attention. The log is in `logs` in the data folder.
- *Nothing opens at localhost:18743*: look in `logs/start-problem.log`.
- *The database was damaged*: the DVR puts back its last good copy, made every night in `backups` in the data folder. The damaged file is kept in `before-restore`. Check what you booked since that copy.
- *"ffmpeg isn't on this computer"*: install it and restart the DVR.
- *A recording stops when a second one starts*: your provider allows fewer streams than you entered.

Report a problem with the version, your system and the lines from the log. Leave out your provider links: they hold your login.

## Build it yourself

See [CONTRIBUTING.md](CONTRIBUTING.md).

## Fair use

Only record what you are allowed to record, for yourself. This project has nothing to do with Plex, Jellyfin, Emby, Sonarr or any TV provider, and can't help you find one.

## License

[GPL-3.0](LICENSE). What it builds on is listed in [THIRD-PARTY.md](THIRD-PARTY.md).
