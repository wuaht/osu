<p align="center">
  <img width="500" alt="osu! logo" src="assets/lazer.png">
</p>

# slop!

A vibe-coded and (primarily) mapping client. 

This is a secret independant fork of [osu!lazer](https://github.com/ppy/osu) i made for myself which primarily focuses on the editor which implements some stable stuff + other features with the help of Claude Opus 5.5 (i'm not proud of it either ok).

Lead developer [peppy](https://github.com/peppy) has stated [his opinion about AI slop lazer forks](https://youtu.be/hxz6ieZx_jQ?si=TXHoS4Jv6AuUqKWy&t=660) and I agree with his stance so since this is a lead prime example, I'm not publicly promoting this client in any way as to not support this type of development any further and if you've somehow found it, congrats you're one of the very few people who know about this client.

## License

**slop!** is a fork of [osu!](https://github.com/ppy/osu) and uses a
[fork of osu-framework](https://github.com/wuaht/osu-framework).
The source code is licensed under the [MIT License](https://opensource.org/licenses/MIT).
See the [LICENCE](https://github.com/wuaht/osu/blob/slop/LICENCE) file for details.

This project is not affiliated with or endorsed by ppy Pty Ltd, and it is non-commercial.

The "osu!" and "ppy" names and branding are protected by trademark law
and are **not** covered by the MIT License.

The [game's resources](https://github.com/wuaht/osu-resources) are forked from
[ppy/osu-resources](https://github.com/ppy/osu-resources) and are covered by a separate license:
[CC BY-NC 4.0](https://creativecommons.org/licenses/by-nc/4.0/).

## Online functionality
Since this is **not** an official client scores will not submit. (only few online features work)

It is possible to create a (or multiple) local offline accounts to track your scores if you would rather stay off of Bancho completely.

The client also has beatmap mirror support (only Mino tested), so you don't even have to login to download maps

## Long List of Features: [features.md](features.md)

## Installing

Install the client with `slop-win-Setup.exe` from the [latest release](https://github.com/wuaht/osu/releases/latest); it updates itself from these releases and installs independently of osu!(lazer). <- hopefully
For new features early install the [nightly release](https://github.com/wuaht/osu/releases). 

## Building
Building this client requires local osu-framework and osu-resources checkouts:** clone [wuaht/osu-framework](https://github.com/wuaht/osu-framework) and [wuaht/osu-resources](https://github.com/wuaht/osu-resources) (both on branch `slop`) next to this repository (`../osu-framework` and `../osu-resources`), as it references them directly instead of the NuGet packages (needed for features like frosted sliders and custom assets).
Btw for a proper environment check out the [original readme](https://github.com/ppy/osu/blob/master/README.md#developing-osu) on how to set it up.

osu!fps lives in its own repository ([wuaht/osu-fps](https://github.com/wuaht/osu-fps), where it can also be downloaded as a ruleset for osu!lazer) and is included as the `osu-fps` submodule, so clone with `--recurse-submodules` (or run `git submodule update --init` afterwards).

```shell
git clone -b slop https://github.com/wuaht/osu-framework ../osu-framework
git clone -b slop https://github.com/wuaht/osu-resources ../osu-resources
```

For macOS there are untested, unsigned portable builds (`slop-osx-arm64-portable.zip` for Apple Silicon, `slop-osx-x64-portable.zip` for Intel) without auto-updates; after extracting, run `xattr -cr slop` once, then start `slop/osu!`. Releases are built with `release-build.ps1` (`-Platforms win,linux,osx`), which runs on Windows and Linux.

### Linux

If the [latest release](https://github.com/wuaht/osu/releases/latest) has a `slop.AppImage`, make it executable and start it; it updates itself. Otherwise (or for development) build it yourself, such a build doesn't update itself:

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (e.g. `sudo apt install dotnet-sdk-10.0`, `sudo pacman -S dotnet-sdk` or via [dotnet-install](https://learn.microsoft.com/dotnet/core/install/linux-scripted-manual#scripted-install)) and git.
2. Clone everything next to each other:

```shell
git clone -b slop https://github.com/wuaht/osu-framework
git clone -b slop https://github.com/wuaht/osu-resources
git clone -b slop --recurse-submodules https://github.com/wuaht/osu
```

3. Build it (this creates a self-contained build in `~/slop`):

```shell
cd osu
dotnet publish osu.Desktop/osu.Desktop.csproj -c Release -r linux-x64 --self-contained true -o ~/slop
```

4. Start it with `~/slop/osu!`.
    
To update, run `git pull` in all three folders (plus `git submodule update` in `osu`) and run the `dotnet publish` command again.

For development, `scripts/run.sh` has all the Rider run configurations (client, tests, benchmarks, osu!fps DLL, installer and releases). Run it without arguments for a menu, or with `--help` for the options. The osu!fps and release ones need PowerShell (`dotnet tool install -g powershell --version '7.6.*'`), AppImages also need `squashfs-tools`.

## Contributing

You are welcome to open an issue/pull request.

If you didn't already notice by now everything i added (except for logo) was made using Claude Opus 5.5, which is why *slop!* is an independant fork and is not intended to be merged into
upstream ([they don't accept AI](https://github.com/ppy/osu/blob/master/README.md#contributing)).

## Credits
- [Khangaroo](https://github.com/khang06) <img width="17" alt="iykyk" src="assets/credit-khang.png">
- [McOsu](https://github.com/McKay42/McOsu) <img width="17" alt="McOsu" src="assets/credit-mcosu.png">
- [Mapping Tools](https://github.com/olibomby/mapping_tools) <img width="17" alt="Mapping Tools" src="assets/credit-mt.png">
- [osucad](https://github.com/minetoblend/osucad) <img width="17" alt="osucad" src="assets/credit-osucad.png"> & his [osu! fork](https://github.com/minetoblend/osu)
- [Slider Painter](https://osu.ppy.sh/community/forums/topics/1842546)
- [Timing Analyzer](https://osu.ppy.sh/users/126198)
- claude
- and probably others