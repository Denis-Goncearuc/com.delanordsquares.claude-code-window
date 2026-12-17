using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.Toolbars;
using UnityEngine;

namespace DelanordSquares.ClaudeCode
{
    /// <summary>
    /// Main toolbar: a "Claude Code" button that launches with the active profile of <see cref="ClaudeCodeConfig"/>,
    /// and a profile dropdown. See Docs/ClaudeCodeWindow.md.
    /// </summary>
    static class ClaudeCodeToolbar
    {
        const string LaunchPath = "Claude Code/Launch";
        const string ProfilePath = "Claude Code/Profile";

        [MainToolbarElement(LaunchPath, defaultDockPosition = MainToolbarDockPosition.Right)]
        static MainToolbarElement CreateLaunchButton()
        {
            var cfg = ClaudeCodeConfig.Instance;
            string where = cfg.launchTarget switch
            {
                ClaudeCodeConfig.LaunchTarget.Terminal => "a terminal",
                _ => "the tabbed window in Unity",
            };
            return new MainToolbarButton(
                new MainToolbarContent("Claude Code", $"Launch Claude Code ({cfg.Active.name}) in {where}"),
                Launch);
        }

        [MainToolbarElement(ProfilePath, defaultDockPosition = MainToolbarDockPosition.Right)]
        static MainToolbarElement CreateProfileDropdown()
        {
            var cfg = ClaudeCodeConfig.Instance;
            return new MainToolbarDropdown(new MainToolbarContent(cfg.Active.name, "Claude Code profile"), ShowMenu);
        }

        [InitializeOnLoadMethod]
        static void Init()
        {
            ClaudeCodeConfig.Changed -= RefreshToolbar;
            ClaudeCodeConfig.Changed += RefreshToolbar;
        }

        static void RefreshToolbar()
        {
            MainToolbar.Refresh(LaunchPath);
            MainToolbar.Refresh(ProfilePath);
        }

        static void ShowMenu(Rect rect)
        {
            var cfg = ClaudeCodeConfig.Instance;
            var menu = new GenericMenu();
            for (int i = 0; i < cfg.profiles.Count; i++)
            {
                int index = i;
                var p = cfg.profiles[i];
                string label = string.IsNullOrWhiteSpace(p.configDirectory) ? p.name : $"{p.name}   ({p.configDirectory})";
                menu.AddItem(new GUIContent(label.Replace('/', '∕')), i == cfg.activeProfile, () => cfg.SetActive(index));
            }
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("Open Claude Code tabs"), false, ClaudeCodeConsoleWindow.Open);
            menu.AddItem(new GUIContent("Open in terminal"), false, OpenTerminal);
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("Edit config"), false, () =>
            {
                Selection.activeObject = cfg;
                EditorGUIUtility.PingObject(cfg);
            });
            menu.DropDown(rect);
        }

        public static void Launch()
        {
            switch (ClaudeCodeConfig.Instance.launchTarget)
            {
                case ClaudeCodeConfig.LaunchTarget.Terminal: OpenTerminal(); break;
                default: ClaudeCodeConsoleWindow.Open(); break;
            }
        }

        /// <summary>Opens interactive Claude Code in Windows Terminal (or PowerShell) with the active profile.</summary>
        public static void OpenTerminal()
        {
            var profile = ClaudeCodeConfig.Instance.Active;
            string root = ClaudeCodeRunner.ProjectRoot;

            // Passed with -EncodedCommand, so prompts and paths need no shell escaping.
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(BuildTerminalScript(profile)));
            string psArgs = $"-NoLogo -NoExit -EncodedCommand {encoded}";

            string wt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "wt.exe");
            var psi = File.Exists(wt)
                ? new ProcessStartInfo(wt, $"-d \"{root}\" powershell.exe {psArgs}")
                : new ProcessStartInfo("powershell.exe", psArgs) { WorkingDirectory = root };
            psi.UseShellExecute = true;
            try { Process.Start(psi); }
            catch (Exception ex) { UnityEngine.Debug.LogError($"[Claude Code] Could not open a terminal: {ex.Message}"); }
        }

        /// <summary>PowerShell script that selects the profile's account and starts interactive claude in the project.</summary>
        internal static string BuildTerminalScript(ClaudeCodeConfig.Profile profile)
        {
            string root = ClaudeCodeRunner.ProjectRoot;
            var script = new StringBuilder();
            string dir = profile.ResolvedConfigDirectory;
            script.Append(dir != null
                ? $"$env:CLAUDE_CONFIG_DIR = {PsQuote(dir)}; "
                : "Remove-Item Env:CLAUDE_CONFIG_DIR -ErrorAction SilentlyContinue; ");
            script.Append($"$Host.UI.RawUI.WindowTitle = {PsQuote("Claude Code · " + profile.name)}; ");
            script.Append($"Set-Location -LiteralPath {PsQuote(root)}; ");
            script.Append("& ").Append(PsQuote(ClaudeCodeRunner.ResolveExecutable()));
            foreach (var a in ClaudeCodeRunner.ProfileArguments(profile)) script.Append(' ').Append(PsNativeArg(a));
            if (!string.IsNullOrWhiteSpace(profile.extraArguments)) script.Append(' ').Append(profile.extraArguments.Trim());
            return script.ToString();
        }

        static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

        // Windows PowerShell 5.1 drops embedded double quotes when passing arguments to a native exe; pre-escape them.
        static string PsNativeArg(string s) => PsQuote(s.Replace("\"", "\\\""));
    }
}
