using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace DelanordSquares.ClaudeCode
{
    /// <summary>
    /// Claude Code launch settings: which account (config folder) to use and how to start the CLI.
    /// One per project, in Assets/Data/Settings or Assets/Settings (see ClaudeCodeSetup).
    /// </summary>
    public class ClaudeCodeConfig : ScriptableObject
    {
        public enum PermissionMode { Default, AcceptEdits, Plan }
        // Values are saved by number: keep them. 0 was the removed chat window and now opens the console.
        public enum LaunchTarget { Terminal = 1, EditorConsole = 2 }

        [Serializable]
        public class Profile
        {
            [Tooltip("Shown in the toolbar and window header.")]
            public string name = "Main";

            [Tooltip("Claude config folder = which account. Empty uses the default (~/.claude). " +
                     "For another account use e.g. ~/.claude-work, then log in once via 'Open in terminal'.")]
            public string configDirectory = "";

            [Tooltip("Model alias or id passed as --model (e.g. opus, sonnet, haiku). Empty = account default.")]
            public string model = "";

            public PermissionMode permissionMode = PermissionMode.AcceptEdits;

            [Tooltip("Passed as --append-system-prompt.")]
            [TextArea(2, 6)] public string appendSystemPrompt = "";

            [Tooltip("Space-separated tool rules passed as --allowedTools, e.g. Bash(git status) Bash(unity:*)")]
            public string allowedTools = "";

            [Tooltip("Any other CLI arguments, appended as typed.")]
            public string extraArguments = "";

            public string ResolvedConfigDirectory => string.IsNullOrWhiteSpace(configDirectory) ? null : ExpandPath(configDirectory);

            public string PermissionModeArg => permissionMode switch
            {
                PermissionMode.AcceptEdits => "acceptEdits",
                PermissionMode.Plan => "plan",
                _ => "default",
            };
        }

        [Tooltip("What the toolbar button opens.")]
        public LaunchTarget launchTarget = LaunchTarget.EditorConsole;

        [Tooltip("Path to claude.exe. Empty = %USERPROFILE%\\.local\\bin\\claude.exe, then PATH.")]
        public string executablePath = "";

        public int activeProfile;
        public List<Profile> profiles = new() { new Profile() };

        public static event Action Changed;

        public Profile Active
        {
            get
            {
                if (profiles.Count == 0) profiles.Add(new Profile());
                return profiles[Mathf.Clamp(activeProfile, 0, profiles.Count - 1)];
            }
        }

        public void SetActive(int index)
        {
            activeProfile = Mathf.Clamp(index, 0, profiles.Count - 1);
            SaveAndNotify();
        }

        public void SaveAndNotify()
        {
            EditorUtility.SetDirty(this);
            AssetDatabase.SaveAssetIfDirty(this);
            Changed?.Invoke();
        }

        void OnValidate() => EditorApplication.delayCall += () => Changed?.Invoke();

        static ClaudeCodeConfig instance;

        /// <summary>Loads the project's config asset, creating it in the settings folder if there is none.</summary>
        public static ClaudeCodeConfig Instance
        {
            get
            {
                if (instance != null) return instance;
                var guids = AssetDatabase.FindAssets("t:" + nameof(ClaudeCodeConfig));
                if (guids.Length > 0)
                    return instance = AssetDatabase.LoadAssetAtPath<ClaudeCodeConfig>(AssetDatabase.GUIDToAssetPath(guids[0]));

                // Created outside the package folder: package updates replace that folder, and this is per-project data.
                return instance = ClaudeCodeSetup.CreateClaudeCodeConfig();
            }
        }

        public static string ExpandPath(string path)
        {
            path = Environment.ExpandEnvironmentVariables(path.Trim());
            if (path.StartsWith("~"))
                path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
            return Path.GetFullPath(path);
        }
    }
}
