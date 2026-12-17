# Changelog

## 1.3.0 - 2026-12-16

- On import, creates ClaudeCodeConfig in Assets/Data/Settings (or Assets/Settings) when the project has none
- An existing config anywhere in the project is used as is
- Script icon for the console window (shows with Icon Assigner 1.3.0 installed)

## 1.2.0 - 2026-12-16

- Removed the Chat and IMGUI windows; the tabbed console is the only window.
- A Launch Target set to the chat window opens the console.

## 1.1.1 - 2026-12-16

- Clicking into a console tab gives it keyboard focus again
- ClaudeCodeConfig has its own script icon (needs Icon Assigner 1.1.1 installed to show)

## 1.1.0 - 2026-12-16

- Own assembly: DelanordSquares.ClaudeCodeWindow.Editor.
- Namespace DelanordSquares.ClaudeCode. The old top-level Editor.Claude namespace broke class X : Editor scripts in importing projects.
- package.json manifest (UPM format).

## 1.0.0 - 2026-12-16

- First release as a package (moved out of Waiter Simulator 2's Assets/Scripts/Editor/Claude).
- A missing ClaudeCodeConfig asset is now created in Assets/Settings/Editor instead of next to the script.
