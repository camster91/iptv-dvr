# What IPTV DVR builds on

| Part | License | Where |
|---|---|---|
| [.NET and ASP.NET Core](https://github.com/dotnet/dotnet) | MIT | in every download |
| [SQLite](https://sqlite.org), packaged by [SourceGear](https://github.com/ericsink/SQLitePCL.raw) | public domain; package Apache-2.0 | in every download |
| [React](https://github.com/facebook/react) | MIT | web pages |
| [Inter](https://github.com/rsms/inter), packaged by [Fontsource](https://github.com/fontsource/fontsource) | SIL Open Font License 1.1 | web pages |
| [FFmpeg](https://ffmpeg.org) with x264 and others, built by [BtbN](https://github.com/BtbN/FFmpeg-Builds) | GPL-3.0 | Windows download, as separate programs in `tools/ffmpeg` |
| FFmpeg from Ubuntu | GPL-2.0 or later | Docker image, as separate programs |
| [Comskip](https://github.com/erikkaashoek/Comskip) from Ubuntu | GPL-2.0 | Docker image, as a separate program |

The exact FFmpeg build in the Windows download is named in `packaging/windows/ffmpeg.env`. Its source is at <https://github.com/FFmpeg/FFmpeg>, at the commit in the file name, and the build scripts are at <https://github.com/BtbN/FFmpeg-Builds>. The sources of the Ubuntu packages are at <https://packages.ubuntu.com>.

The Windows installer is made with [Inno Setup](https://jrsoftware.org/isinfo.php).
