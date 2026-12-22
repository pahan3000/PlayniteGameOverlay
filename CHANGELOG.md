# Changelog

## 1.0.4

### New
- Option to block controller input to the game while the overlay is open (experimental, can be turned off per game)
- Option to disable controller rumble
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
