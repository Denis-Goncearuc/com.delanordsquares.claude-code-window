using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace DelanordSquares.ClaudeCode
{
    /// <summary>
    /// Helpers for starting the local Claude Code CLI: where it is, the project folder it runs in, and the
    /// arguments a profile adds. Used by the console tabs and the toolbar's "Open in terminal".
    /// </summary>
    public static class ClaudeCodeRunner
    {
        public static string ProjectRoot => Path.GetDirectoryName(Application.dataPath);

        /// <summary>CLI arguments from the profile (model, permissions, prompt, tools); extraArguments are appended raw by callers.</summary>
        public static List<string> ProfileArguments(ClaudeCodeConfig.Profile profile)
        {
            var args = new List<string> { "--permission-mode", profile.PermissionModeArg };
            if (!string.IsNullOrWhiteSpace(profile.model)) args.AddRange(new[] { "--model", profile.model.Trim() });
            if (!string.IsNullOrWhiteSpace(profile.appendSystemPrompt))
                args.AddRange(new[] { "--append-system-prompt", profile.appendSystemPrompt.Trim() });
            if (!string.IsNullOrWhiteSpace(profile.allowedTools))
                args.AddRange(new[] { "--allowedTools", profile.allowedTools.Trim() });
            return args;
        }

        /// <summary>Joins arguments with Windows command-line quoting (CommandLineToArgvW rules).</summary>
        public static string JoinWindowsArgs(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '\n', '"' }) < 0) { sb.Append(a); continue; }
                sb.Append('"');
                int backslashes = 0;
                foreach (char c in a)
                {
                    if (c == '\\') { backslashes++; continue; }
                    if (c == '"') sb.Append('\\', backslashes * 2 + 1);
                    else sb.Append('\\', backslashes);
                    backslashes = 0;
                    sb.Append(c);
                }
                sb.Append('\\', backslashes * 2).Append('"');
            }
            return sb.ToString();
        }

        /// <summary>claude.exe: the config's Executable Path, else %USERPROFILE%\.local\bin\claude.exe, else PATH.</summary>
        public static string ResolveExecutable()
        {
            string custom = ClaudeCodeConfig.Instance.executablePath;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                custom = ClaudeCodeConfig.ExpandPath(custom);
                if (File.Exists(custom)) return custom;
            }

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string local = Path.Combine(home, ".local", "bin", "claude.exe");
            return File.Exists(local) ? local : "claude"; // fall back to PATH
        }
    }
}
