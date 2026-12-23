<p align="center"><img src="docs/logo.png" width="180" alt="SilkSync logo"></p>

# SilkSync

**Sync your Hollow Knight: Silksong save between a modded Nintendo Switch and the Steam version on your PC — over Wi-Fi, both ways, achievements included.**

Play on the Switch, press a button, keep playing on the PC (and back again). No SD-card shuffling, no manual save conversion.

> **Unofficial fan project.** Not affiliated with or endorsed by Team Cherry, Nintendo or Valve.
> Hollow Knight: Silksong is a trademark of Team Cherry. You need your own copy of the game on both platforms.

## Features

- **Two-way sync over your local network** — the Switch finds the PC by itself.
- **Automatic conversion** between the Switch save format and the Steam (PC) format, checked byte-for-byte before anything is written.
- **Achievements both ways** — achievements earned on the Switch are unlocked on Steam, and Steam's are added to the Switch save.
- **Backups before every change**, on both sides. Pick any backup and put it back on the Switch or the PC.
  If a sync fails halfway, the original save is put back as it was.
- **All four save slots** side by side, with each save's **completion, exact play time, area** (e.g. *The Slab*), **masks, rosaries, shell shards** and **game version**.
- The backup lists show whether a backup is **the same save** as what you have now (compared by its contents) or how much **older or newer** it is.
- Warns you when you're about to overwrite a save with **more play time**.
- **Handles different game versions**: a save from a newer PC game is marked for the Switch's version, so that the Switch loads it.
- PC app for **Windows** and **Linux** (beta).

## Screenshots

| Switch | PC |
|---|---|
| ![SilkSync on the Switch: both saves side by side](docs/switch-home.jpg) | ![SilkSync on the PC: status and PC save](docs/pc-window.png) |
| ![Backups screen on the Switch](docs/switch-backups.jpg) | ![Backups window on the PC](docs/pc-backups.png) |
| ![The Switch asks before it replaces a save, slot by slot](docs/switch-confirm.jpg) | ![The PC app on Linux](docs/pc-linux.png) |

The saves in these pictures are made-up examples. The last PC picture is the Linux app.

## Requirements

| Switch | PC |
|---|---|
| Custom firmware (e.g. Atmosphère) with the Homebrew Menu | Windows 10 or 11, or 64-bit Linux |
| Hollow Knight: Silksong, played at least once | Hollow Knight: Silksong on **Steam**, played at least once |
| Connected to the same network as the PC | Steam running (for achievements) |

Both devices must be on the **same local network**. A VPN on the PC can get in the way.

On Linux, saves sync with both the native Linux version of the game and the Windows version under Proton.
Achievements need the native version, because SilkSync uses the game's own `libsteam_api.so`.
The tray icon needs a desktop with StatusNotifierItem support (KDE Plasma, or GNOME with the AppIndicator extension).

## Install

1. Download the latest `SilkSync-x.y.z.zip` from [Releases](../../releases).
2. **Switch:** copy the `switch` folder from `Switch SD card` to the root of your SD card
   (you'll get `sd:/switch/SilkSync/SilkSync.nro`).
3. **PC:** extract the `PC` folder anywhere you like (e.g. `Documents\SilkSync`) and run `SilkSync.exe`.
   - When Windows asks, **allow SilkSync on your network** — it listens on port **47810** (TCP and UDP) for the Switch.
   - It lives in the system tray. Closing the window hides it; use the tray icon to open it or exit.
   - Optional: tick **Start with Windows**.
4. **Linux PC:** download `SilkSync-x.y.z-linux-x64.tar.gz` instead, extract it and run `SilkSync`:

   ```sh
   mkdir -p ~/.local/share/SilkSync
   tar -xzf SilkSync-x.y.z-linux-x64.tar.gz -C ~/.local/share/SilkSync --strip-components=1
   ~/.local/share/SilkSync/SilkSync
   ```

   - Optional menu entry (it expects the folder above):
     ```sh
     cp ~/.local/share/SilkSync/silksync.desktop ~/.local/share/applications/
     mkdir -p ~/.local/share/icons/hicolor/256x256/apps
     cp ~/.local/share/SilkSync/silksync.png ~/.local/share/icons/hicolor/256x256/apps/
     ```
   - Optional: tick **Start on login**. It adds `~/.config/autostart/silksync.desktop`.
   - **Only if the Switch can't find the PC and a firewall is on:** allow port **47810** (TCP and UDP). Without a firewall, skip this. Use the line for your firewall:
     ```sh
     sudo ufw allow 47810/tcp && sudo ufw allow 47810/udp      # ufw (Ubuntu, Mint)
     sudo firewall-cmd --permanent --add-port=47810/tcp --add-port=47810/udp && sudo firewall-cmd --reload   # firewalld (Fedora)
     ```

### Update from an older version

Update **both** the Switch and the PC. Your backups are kept.

1. **PC:** right-click the SilkSync tray icon and choose **Exit**, then copy the new files over the old ones in the same folder.
2. **Switch:** copy the `switch` folder to the root of your SD card again and replace the old file.

## Use

**Close the game on both sides before syncing** (on the Switch: Home, then X).

On the Switch, open **SilkSync** from the Homebrew Menu. It finds the PC and shows both saves side by side.

| Button | Does |
|---|---|
| **A** | Send the Switch save to the PC |
| **Y** | Get the PC save onto the Switch |
| **X** | Refresh / search for the PC again |
| **−** | Type the PC's address yourself (shown in the PC window) |
| **L** | Backups |
| **R** | Switch user (if several profiles have a Silksong save) |
| **+** | Exit |

Every sync asks you to confirm first and shows what will replace what, slot by slot.
It copies **every slot that has a save** on the sending side. Slots that are empty there are left alone on the other side.

After sending a save to the PC, if Steam asks about a **cloud conflict** when you start the game, choose the **local** save.

### Backups

A backup is made automatically before every sync, on whichever side is being replaced:

- **Switch:** `sd:/switch/SilkSync/backups/`
- **PC:** the `backups` folder next to `SilkSync.exe` (or `%LOCALAPPDATA%\SilkSync\backups` if that folder isn't writable)
- **Linux PC:** the `backups` folder next to `SilkSync` (or `~/.local/share/SilkSync/backups` if that folder isn't writable)

The newest 30 are kept on each side. Folders of your own whose names don't start with a date and time are never deleted. To restore one:

- **On the Switch:** press **L**, pick a backup (hold up/down to scroll, left/right for a page), then **A** (put it on the Switch) or **Y** (put it on the PC).
- **On the PC:** click **Backups**, pick one, then **Put on this PC**.

Restoring replaces the save slots in that backup and their restore points; achievements are never removed. The save being replaced is backed up first, so a restore can always be undone.
**Delete all backups** asks first; on the PC they go to the Recycle Bin (the Trash on Linux), on the Switch they're deleted for good.

## Achievements — please read

Steam achievements are unlocked through **Steam Achievement Manager**'s library (`SAM.API.dll`), the same way the SAM tool does it.
On Linux, SilkSync calls the same Steam functions through the game's own `libsteam_api.so` and ships no Steam library.
It only ever unlocks achievements that your Switch save has already earned, and it never removes any.
Changing achievements on your Steam account this way is **at your own risk**.

## Troubleshooting

- **"PC not found"** — make sure SilkSync is running on the PC, both are on the same network, and Windows Firewall allows SilkSync
  (Windows Security → Firewall → Allow an app). Turn off a VPN on the PC, or press **−** on the Switch and type the address shown in the PC window.
- **"Close Silksong first"** — the save is only complete once the game is closed.
- **The Switch says the save needs a newer game version** — when the PC's game is newer, SilkSync marks the save with the game version
  of the Switch's own saves. If every slot on the Switch already has the newer version (from a sync with SilkSync 1.0.0),
  it can't tell: restore an older Switch backup first (**L**), then get the PC save again.
- **Achievements skipped** — Steam must be running and signed in to the account that owns the game.
- Something went wrong? Your previous save is in the backups (see above). The PC log is `silksync.log` next to `SilkSync.exe`.
- **Linux: SilkSync does not start**: run it from a terminal. If the error mentions `libICE` or `libSM`, install them. Most desktops already have both:
  `sudo apt install libice6 libsm6` (Ubuntu, Debian), `sudo dnf install libICE libSM` (Fedora) or `sudo pacman -S libice libsm` (Arch).
- **Linux: "PC not found"**: if a firewall is on, allow port 47810 (see Install).
- **Linux: wrong save folder**: SilkSync picks the newest save among native Steam, Flatpak Steam and Proton.
  To use another folder, start it with `SILKSYNC_PC_SAVE_DIR=/path/to/save/folder`.

## How it works

- The Switch app (C, libnx) reads the Silksong save, keeps backups on the SD card, and talks to the PC over TCP/UDP port 47810.
  It finds the PC with a broadcast, falling back to the last address used and then a scan of the local network.
- The PC app (C#, .NET Framework 4 on Windows, .NET 10 with Avalonia on Linux) converts between formats: Switch saves are plain JSON, Steam saves are the same JSON
  encrypted with the game's fixed save key (the same one every Silksong save editor uses). Every converted file is converted
  back and compared with the original before anything is written.
- Nothing leaves your local network. There are no accounts, servers, telemetry or API keys.

## Building from source

Requirements: Windows, and for the Switch app [devkitPro](https://devkitpro.org/wiki/Getting_Started) with `switch-dev`.

```powershell
.\build.ps1              # art, PC app, Switch app, and release\SilkSync-x.y.z.zip
.\build.ps1 -SkipSwitch  # PC app only
```

The repository folder must not contain spaces (devkitPro's `make` can't handle them).
All images and the Switch font sheets are generated from code by `art/make_art.cs`.

The Linux PC app builds on Linux with the [.NET 10 SDK](https://dotnet.microsoft.com/download) and `libgdiplus` (for the art step):

```sh
./build.sh   # art, then release/SilkSync-x.y.z-linux-x64.tar.gz
```

`build.sh` finds `dotnet` on `PATH` or in `~/.dotnet`, or set `DOTNET=/path/to/dotnet`.

| Folder | What |
|---|---|
| `switch/` | Switch homebrew app (`source/main.c`, `source/gfx.c`) |
| `pc/` | PC companion app (`SilkSync.cs`). `pc/linux/` has the Linux window, tray and Steam code |
| `art/` | Logo/background/font-sheet generator and the area table |
| `assets/fonts/` | Fonts (SIL Open Font License) |

## Credits

- [@VioletTides](https://github.com/VioletTides): the Linux version of the PC app ([#2](https://github.com/notrealryan/SilkSync/pull/2))
- [@brkss](https://github.com/brkss): the fix for saves from a newer game version ([#1](https://github.com/notrealryan/SilkSync/pull/1))
- [Steam Achievement Manager](https://github.com/gibbed/SteamAchievementManager) by gibbed (zlib license) — `SAM.API.dll`
- [libnx](https://github.com/switchbrew/libnx) and [devkitPro](https://devkitpro.org)
- Fonts: [Cinzel](https://github.com/NDISCOVER/Cinzel), [EB Garamond](https://github.com/octaviopardo/EBGaramond12), [Noto Sans](https://github.com/notofonts/latin-greek-cyrillic) (SIL OFL 1.1)
- [silkedit](https://github.com/akhoury6/silkedit) — used as a reference for which game scenes belong to which area

See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## AI disclosure

SilkSync was built with AI assistance: it was developed together with **Claude** (Anthropic's AI assistant), and tested on a real
modded Switch and the Steam version of the game. Please report anything that doesn't work in [Issues](../../issues).

## License

[MIT](LICENSE) © notrealryan
