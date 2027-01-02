# Changelog

## Unreleased

- GTX 16 ray tracing: Suspend freezes the game without minimizing it, so it can be resumed
- Suspend switches to the app you used before the game, like Alt+Tab
- GTX 16 ray tracing: games started from Playnite now get the same defaults as run_game.bat (16 and 64 wave shaders, less video memory)
- VRAM limit: the game settings show whether the limit worked last time, and a notification says when it did not
- VRAM limit: works with GTX 16 ray tracing again; the overlay applies it itself, as the RT layer dropped its own limit
- GTX 16 ray tracing no longer manages ReShade (that is ReShade Manager's job): its ReShade switch is gone
- VRAM fix: new switch to allow it in Easy Anti-Cheat games (off by default), also per game
- GTX 16 ray tracing: now loads when Playnite runs as administrator
- GTX 16 ray tracing: Easy Anti-Cheat games keep the files while the switch is on, like other games
- VRAM limit: with DXVK the live budget is limited too, and it no longer clashes with GTX 16 ray tracing
- Downloads, Installed components and Updates sections work like the other extensions; GTX 16 ray tracing has its own settings section (GTX 16xx cards only)
- Fixed the wrong Cheat Engine version number
- Cheats: FLiNG trainer and Cheat Engine are listed separately, use either one
- GTX 16 ray tracing: the VRAM limit now works with it (needs the updated RT layer)
- GTX 16 ray tracing: Suspend does not minimize the game
- GTX 16 ray tracing: the files stay in the game folder while the switch is on
- GTX 16 ray tracing: ReShade now works with it (loaded as a Vulkan layer)
- GTX 16 ray tracing: per-game settings for ReShade, logs and crash tracking
- GTX 16 ray tracing: build from and use your own source folder
- Trainer is muted, starts minimised and hands focus back
- Saved cheats are sent more slowly, and only after the game has had 45 seconds to load
- Trainer: the game is also recognised by its install folder, and what happens is written to trainer.log
- The game's trainer is closed when the game exits
- Saved cheats are now sent when the trainer starts after the game, without opening the overlay again
- Cheat switches for every game: the list is read from the trainer's FLiNG page on Download / Update
- Number fields for FOV, speeds, multipliers and other value cheats
- Trainer section in each game's settings window
- Optional Trainer button: download a FLiNG trainer for the game, start it (also with the game), import or remove it
- Trainer panel in the overlay: switches a running FLiNG trainer and remembers switches and values per game (Cronos built in)
- VRAM budget override (Settings > Advanced and per game), loaded as a proxy DLL under a free name (dxgi, version, winmm or winhttp)
- VRAM limit "Auto": adjusts itself after each session; the VRAM log now also records FPS (needs RTSS)
- Trainer panel keeps the other overlay panels in place; switches are applied faster
- Trainer switches are sent as soon as they are clicked; VRAM limit "Auto" in the global settings too
- VRAM guard can be switched from the right-click game menu
- VRAM override, guard and log can be set per game
- VRAM presets for your graphics card; the dedicated GPU is shown, not the integrated one
- Optional VRAM guard for any GPU (Settings > Advanced)
- Optional VRAM log, one CSV per game session (Settings > Advanced)

- Unreal Engine and Easy Anti-Cheat games are no longer minimized when the overlay opens
- Exophase rarity and pictures for PS4 ports
- Achievement pictures from the list, and a "Refresh RecompNite achievements" menu item
- Achievement lists for RecompNite games are downloaded automatically
- Trophies of native PS4 ports (Shadow of the Colossus, Bloodborne ports) in the overlay and Playnite Achievements

## 1.0.4

### New
- Desktop controller navigation for the sidebar and sidebar pages such as RecompNite
- Achievements for RecompNite games, read from RecompLauncher
- Option to block controller input to the game while the overlay is open (experimental, can be turned off per game)
- Option to disable controller rumble
- Import Steam games, installed or not, without signing in (main menu)
- Run all games on the NVIDIA GPU (PCs with integrated graphics), through Windows settings, the NVIDIA Control Panel or both
- Better save and config folder detection for RecompNite games, recomps and unofficial ports
- Local games get their real titles from game files
- Paused time is passed on to GameActivity

### Improved
- Redesigned desktop achievement view with global stats, sorting, filtering and search
- New pin icon and sharper achievement icons
- Clicking the dimmed background closes the overlay

### Fixed
- Alt+Tab with the overlay open switching to the game itself
- Achievement list flickering when reopening the overlay
- Exit game button press reaching the game
- Steam friends window getting stuck behind the overlay
- Possible freezes and a possible crash when reading achievements
