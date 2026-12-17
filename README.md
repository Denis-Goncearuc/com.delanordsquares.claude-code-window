# Claude Code Window

`com.delanordsquares.claude-code-window` by Delanord Squares. Editor only, Windows.

Runs Claude Code inside the Unity Editor.

- **Tools > Claude Code** and the toolbar **Claude Code** button open a window with a tab per topic. Each tab is a
  real console (`claude` with its own resumable session, or PowerShell) embedded in Unity.
- **Send selection** / right-click **Send to Claude** types the selected assets or scene objects into the prompt.
- **Pick** is an eyedropper for components in the Scene view, Hierarchy and Inspector.
- **ClaudeCodeConfig** asset: account profiles and launch settings. When the package is imported into a project
  that has none, it is created in `Assets/Data/Settings/` (or `Assets/Settings/` when there is no `Assets/Data/`
  folder), outside this folder, so package updates keep it. An existing config anywhere in the project is used as is.
- Needs the Claude Code CLI (`claude`) installed. The JuliaMono font is recommended for the console glyphs.
