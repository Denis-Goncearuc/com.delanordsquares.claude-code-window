using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using UnityEditor;
using UnityEngine;

namespace DelanordSquares.ClaudeCode
{
    /// <summary>
    /// Claude Code inside Unity: one window with a tab per topic. Each tab is a real console (conhost) re-parented
    /// (Win32 SetParent) into this window's view, running <c>claude</c> directly with its own session, or a plain
    /// PowerShell. Only the active tab's console is shown. Unity selection can be typed into the active prompt.
    /// See Docs/ClaudeCodeWindow.md.
    /// </summary>
    public class ClaudeCodeConsoleWindow : EditorWindow, IHasCustomMenu
    {
        public enum TabKind { Claude, PowerShell }

        [Serializable]
        class Tab
        {
            public string title;
            public TabKind kind;
            public string sessionId;     // claude: --session-id on first start, --resume after
            public string profileName;   // account used when the tab was made
            public bool naming;          // waiting for a topic name before starting
            public bool exited;          // the user quit claude / the shell
            public int processId;        // conhost.exe, which owns the console window
            public long consoleHandle;
            [NonSerialized] public double startedAt;
            [NonSerialized] public string error;

            public IntPtr Console => new(consoleHandle);
            public bool HasWindow => consoleHandle != 0 && IsWindow(Console);
        }

        [SerializeField] List<Tab> tabs = new();
        [SerializeField] int active;

        bool visible = true;
        int renaming = -1;
        string nameField = "";
        bool focusNameField;

        const float StripHeight = 21f;

        Tab Active => active >= 0 && active < tabs.Count ? tabs[active] : null;

        [MenuItem("Tools/Claude Code")]
        public static void Open()
        {
            var w = GetWindow<ClaudeCodeConsoleWindow>();
            w.Show();
            w.Focus();
        }

        void OnEnable()
        {
            titleContent = new GUIContent("Claude Code", EditorGUIUtility.IconContent("d_UnityEditor.ConsoleWindow").image);
            EditorApplication.update += Tick;
            EditorApplication.quitting += KillAll;
            StartClickWatcher();
            if (tabs.Count == 0) NewClaudeTab();
            // After a domain reload the consoles are still running; after an Editor restart they are resumed.
            foreach (var tab in tabs)
                if (!tab.naming && !tab.exited && !IsAlive(tab)) Launch(tab);
        }

        void OnDisable()
        {
            EditorApplication.update -= Tick;
            EditorApplication.quitting -= KillAll;
            StopClickWatcher();
        }

        void OnDestroy() => KillAll();

        void OnBecameVisible() { visible = true; UpdateVisibility(); }
        void OnBecameInvisible() { visible = false; UpdateVisibility(); }

        void OnFocus()
        {
            if (Active is { HasWindow: true } t) SetFocus(t.Console);
        }

        public void AddItemsToMenu(GenericMenu menu)
        {
            menu.AddItem(new GUIContent("New Claude topic"), false, NewClaudeTab);
            menu.AddItem(new GUIContent("New PowerShell"), false, NewPowerShellTab);
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("Edit Claude Code config"), false, () =>
            {
                Selection.activeObject = ClaudeCodeConfig.Instance;
                EditorGUIUtility.PingObject(ClaudeCodeConfig.Instance);
            });
        }

        // ---------------------------------------------------------------- tabs

        void NewClaudeTab()
        {
            tabs.Add(new Tab
            {
                title = "",
                kind = TabKind.Claude,
                sessionId = Guid.NewGuid().ToString(),
                profileName = ClaudeCodeConfig.Instance.Active.name,
                naming = true,
            });
            Select(tabs.Count - 1);
            nameField = "";
            focusNameField = true;
        }

        void NewPowerShellTab()
        {
            var tab = new Tab { title = "PowerShell", kind = TabKind.PowerShell, profileName = ClaudeCodeConfig.Instance.Active.name };
            tabs.Add(tab);
            Select(tabs.Count - 1);
            Launch(tab);
        }

        void Select(int index)
        {
            active = Mathf.Clamp(index, 0, tabs.Count - 1);
            renaming = -1;
            UpdateVisibility();
            Repaint();
            if (Active is { HasWindow: true } t) EditorApplication.delayCall += () => { if (t.HasWindow) SetFocus(t.Console); };
        }

        void CloseTab(int index)
        {
            Kill(tabs[index]);
            tabs.RemoveAt(index);
            if (tabs.Count == 0) { active = 0; Repaint(); return; }
            Select(index <= active ? Mathf.Max(0, active - 1) : active);
        }

        void ShowTabMenu(int index)
        {
            var tab = tabs[index];
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("Rename"), false, () => { renaming = index; nameField = tab.title; focusNameField = true; });
            if (!tab.naming)
                menu.AddItem(new GUIContent(tab.kind == TabKind.Claude ? "Restart (resume session)" : "Restart"), false, () =>
                {
                    Kill(tab);
                    Launch(tab);
                });
            if (tab.kind == TabKind.Claude && !tab.naming)
                menu.AddItem(new GUIContent("Copy session id"), false, () => EditorGUIUtility.systemCopyBuffer = tab.sessionId);
            menu.AddSeparator("");
            menu.AddItem(new GUIContent("Close"), false, () => CloseTab(index));
            menu.ShowAsContext();
        }

        // ---------------------------------------------------------------- processes

        void Launch(Tab tab)
        {
            tab.exited = false;
            tab.error = null;
            tab.consoleHandle = 0;
            tab.processId = 0;

            var cfg = ClaudeCodeConfig.Instance;
            var profile = cfg.profiles.FirstOrDefault(p => p.name == tab.profileName) ?? cfg.Active;
            string root = ClaudeCodeRunner.ProjectRoot;
            string configDir = profile.ResolvedConfigDirectory;

            string client;
            if (tab.kind == TabKind.Claude)
            {
                string exe = Path.GetFullPath(ClaudeCodeRunner.ResolveExecutable());
                var args = new List<string>();
                args.AddRange(ClaudeCodeRunner.ProfileArguments(profile));
                args.AddRange(SessionExists(configDir, tab.sessionId)
                    ? new[] { "--resume", tab.sessionId }
                    : new[] { "--session-id", tab.sessionId });
                if (!string.IsNullOrWhiteSpace(tab.title)) args.AddRange(new[] { "--name", tab.title });
                client = ClaudeCodeRunner.JoinWindowsArgs(new[] { exe }.Concat(args));
                if (!string.IsNullOrWhiteSpace(profile.extraArguments)) client += " " + profile.extraArguments.Trim();
            }
            else
            {
                string script = $"Set-Location -LiteralPath {PsQuote(root)}";
                client = "powershell.exe -NoLogo -NoExit -EncodedCommand " +
                         Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            }

            // The account comes from CLAUDE_CONFIG_DIR, which the child inherits from this process, so it is set
            // just for the start.
            SetConsoleFont();
            string previousDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            try
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", configDir);
                tab.processId = StartConsole(client, root);
                tab.startedAt = EditorApplication.timeSinceStartup;
            }
            catch (Exception ex)
            {
                tab.error = $"Could not start: {ex.Message}";
                tab.exited = true;
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousDir);
            }
            Repaint();
        }

        /// <summary>A claude session file exists for this id, so the tab resumes it instead of starting it.</summary>
        static bool SessionExists(string configDir, string sessionId)
        {
            string dir = configDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            string project = new string(ClaudeCodeRunner.ProjectRoot.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
            return File.Exists(Path.Combine(dir, "projects", project, sessionId + ".jsonl"));
        }

        /// <summary>Console title at start; conhost reads its settings from HKCU\Console\&lt;title&gt;.</summary>
        const string ConsoleTitle = "Claude Code (Unity)";

        /// <summary>
        /// Starts <c>conhost.exe &lt;client&gt;</c> hidden (shown once it sits inside this window) and returns its id.
        /// conhost is named explicitly so Windows 11 does not hand the console to Windows Terminal. CreateProcess
        /// is used for STARTUPINFO.lpTitle: it names the settings key, so <see cref="SetConsoleFont"/>
        /// only affects these consoles.
        /// </summary>
        static int StartConsole(string client, string workingDirectory)
        {
            string conhost = Path.Combine(Environment.SystemDirectory, "conhost.exe");
            var si = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpTitle = ConsoleTitle,
                dwFlags = STARTF_USESHOWWINDOW,
                wShowWindow = SW_HIDE,
            };
            var cmd = new StringBuilder($"\"{conhost}\" {client}");
            if (!CreateProcess(conhost, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_NEW_CONSOLE, IntPtr.Zero,
                    workingDirectory, ref si, out var pi))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return pi.dwProcessId;
        }

        /// <summary>
        /// Console font, written to this window's own settings key (see <see cref="StartConsole"/>), so other
        /// consoles are not affected. The console can't borrow glyphs from other fonts (its DirectWrite renderer is
        /// disabled in Windows builds), so the font itself must have Claude's symbols (⏵ ✻ ⎿ ✔ ⏺ …): JuliaMono does.
        /// Without it, Cascadia Mono at least has the block and box glyphs of the logo and frames. A font set by
        /// hand in that key is kept.
        /// </summary>
        static void SetConsoleFont()
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Console\" + ConsoleTitle);
                if (key == null) return;
                if (key.GetValue("UseDx") != null) key.DeleteValue("UseDx");
                string face = key.GetValue("FaceName") as string;
                string wanted = IsFontInstalled(PreferredFont) ? PreferredFont : FallbackFont;
                if (face == null || (face == FallbackFont && wanted == PreferredFont))
                {
                    key.SetValue("FaceName", wanted, RegistryValueKind.String);
                    key.SetValue("FontFamily", 0x36, RegistryValueKind.DWord);
                    key.SetValue("FontWeight", 400, RegistryValueKind.DWord);
                    key.SetValue("FontSize", 0x00100000, RegistryValueKind.DWord);
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[Claude Code] Could not set the console font: {ex.Message}");
            }
        }

        const string PreferredFont = "JuliaMono", FallbackFont = "Cascadia Mono";

        /// <summary>Installed for all users or the current user (Fonts registry entries).</summary>
        static bool IsFontInstalled(string family)
        {
            const string fonts = @"Software\Microsoft\Windows NT\CurrentVersion\Fonts";
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey(fonts);
                if (key != null && key.GetValueNames().Any(n => n.StartsWith(family + " ", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            return false;
        }

        void Kill(Tab tab)
        {
            if (tab.HasWindow) ShowWindow(tab.Console, SW_HIDE);
            if (tab.processId != 0 && IsConhost(tab.processId))
            {
                // /T takes claude / powershell and anything they started down too.
                // Waits, so a restart doesn't start claude while the old one still holds the session.
                try
                {
                    using var p = Process.Start(new ProcessStartInfo("taskkill.exe", $"/PID {tab.processId} /T /F")
                        { CreateNoWindow = true, UseShellExecute = false });
                    p?.WaitForExit(3000);
                }
                catch { /* already gone */ }
            }
            tab.processId = 0;
            tab.consoleHandle = 0;
        }

        void KillAll()
        {
            foreach (var tab in tabs) Kill(tab);
        }

        static bool IsAlive(Tab tab) => tab.processId != 0 && IsConhost(tab.processId);

        static bool IsConhost(int pid)
        {
            try
            {
                var p = Process.GetProcessById(pid);
                return !p.HasExited && p.ProcessName.Equals("conhost", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        void Tick()
        {
            FocusConsoleOnClick();
            bool changed = false;
            foreach (var tab in tabs)
            {
                if (tab.processId == 0) continue;

                if (!IsAlive(tab))
                {
                    tab.processId = 0;
                    tab.consoleHandle = 0;
                    tab.exited = true;
                    changed = true;
                    continue;
                }

                if (tab.HasWindow) continue;
                tab.consoleHandle = FindConsoleWindow(tab.processId).ToInt64();
                if (tab.consoleHandle == 0)
                {
                    if (EditorApplication.timeSinceStartup - tab.startedAt > 10)
                    {
                        Kill(tab);
                        tab.exited = true;
                        tab.error = "Could not find the console window.";
                        changed = true;
                    }
                    continue;
                }
                MakeChildStyle(tab.Console);
                changed = true; // OnGUI places it
            }
            if (changed) Repaint();
        }

        /// <summary>
        /// The console window conhost made. Windows reports a console window as owned by the program running in it
        /// (claude.exe / powershell.exe), so this matches conhost and its child processes.
        /// </summary>
        /// <summary>
        /// A click into the embedded console doesn't give it keyboard focus: conhost doesn't take focus as a child
        /// window, and Unity keeps it on the view that had it. A background thread watches the mouse buttons every
        /// 10 ms (Editor updates are too far apart to see short clicks) and records the window under each press;
        /// here, on the main thread, a press on the active console focuses this window and hands keyboard focus to
        /// the console. Only reads input state: no hook, so a busy Unity never slows the mouse.
        /// </summary>
        void FocusConsoleOnClick()
        {
            long pressedOn = Interlocked.Exchange(ref pressedWindow, 0);
            if (pressedOn == 0 || !visible || Active is not { HasWindow: true } tab) return;
            var under = new IntPtr(pressedOn);
            if (under != tab.Console && !IsChild(tab.Console, under)) return;
            if (GetFocus() == tab.Console) return;

            if (!hasFocus) Focus(); // OnFocus also sets the console focus
            SetFocus(tab.Console);
        }

        long pressedWindow;
        volatile bool watchingClicks;
        Thread clickWatcher;

        void StartClickWatcher()
        {
            if (clickWatcher != null) return;
            watchingClicks = true;
            clickWatcher = new Thread(WatchClicks) { IsBackground = true, Name = "Claude Code click watcher" };
            clickWatcher.Start();
        }

        void StopClickWatcher()
        {
            watchingClicks = false;
            clickWatcher?.Join(200);
            clickWatcher = null;
        }

        void WatchClicks()
        {
            bool wasDown = false;
            while (watchingClicks)
            {
                bool down = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 ||
                            (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0 ||
                            (GetAsyncKeyState(VK_MBUTTON) & 0x8000) != 0;
                if (down && !wasDown && GetCursorPos(out var cursor))
                    Interlocked.Exchange(ref pressedWindow, WindowFromPoint(cursor).ToInt64());
                wasDown = down;
                Thread.Sleep(10);
            }
        }

        static IntPtr FindConsoleWindow(int processId)
        {
            var owners = ChildProcessIds(processId);
            owners.Add((uint)processId);
            IntPtr found = IntPtr.Zero;
            var cls = new StringBuilder(64);
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint pid);
                if (!owners.Contains(pid)) return true;
                cls.Clear();
                GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() != "ConsoleWindowClass") return true;
                found = h;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        static HashSet<uint> ChildProcessIds(int parentId)
        {
            var ids = new HashSet<uint>();
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == INVALID_HANDLE_VALUE) return ids;
            try
            {
                var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                    if (e.th32ParentProcessID == parentId) ids.Add(e.th32ProcessID);
            }
            finally { CloseHandle(snap); }
            return ids;
        }

        // ---------------------------------------------------------------- selection

        [MenuItem("Assets/Send to Claude", false, 2000)]
        [MenuItem("GameObject/Send to Claude", false, 0)]
        static void SendSelectionMenu()
        {
            // GameObject menu items run once per selected object; send once.
            if (sendQueued) return;
            sendQueued = true;
            EditorApplication.delayCall += () =>
            {
                sendQueued = false;
                SendSelection();
            };
        }

        [MenuItem("Assets/Send to Claude", true)]
        [MenuItem("GameObject/Send to Claude", true)]
        static bool SendSelectionValidate() => Selection.objects.Length > 0;

        static bool sendQueued;

        /// <summary>Types the Unity selection into the active tab's prompt (no Enter), opening the window if needed.</summary>
        public static void SendSelection() => SendText(SelectionText());

        /// <summary>Types text into the active tab's prompt (no Enter), opening the window if needed.</summary>
        public static void SendText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var w = HasOpenInstances<ClaudeCodeConsoleWindow>() ? GetWindow<ClaudeCodeConsoleWindow>() : null;
            if (w == null) { Open(); w = GetWindow<ClaudeCodeConsoleWindow>(); }
            w.Show();
            w.Focus();
            if (w.Active is not { HasWindow: true } tab)
            {
                UnityEngine.Debug.LogWarning("[Claude Code] No running tab to send to.");
                return;
            }
            SetFocus(tab.Console);
            foreach (char c in text) PostMessage(tab.Console, WM_CHAR, (IntPtr)c, IntPtr.Zero);
        }

        /// <summary>One line: assets as @file references, scene objects as hierarchy path + scene + components.</summary>
        static string SelectionText()
        {
            var parts = new List<string>();
            foreach (var o in Selection.objects)
            {
                string path = AssetDatabase.GetAssetPath(o);
                if (!string.IsNullOrEmpty(path))
                    parts.Add(path.Contains(' ') ? $"@\"{path}\"" : "@" + path);
                else if (o is GameObject go)
                {
                    var comps = go.GetComponents<Component>().Select(c => c ? c.GetType().Name : "Missing");
                    parts.Add($"[GameObject '{HierarchyPath(go.transform)}' in scene '{go.scene.name}' ({string.Join(", ", comps)})]");
                }
                else
                    parts.Add($"[{o.name} ({o.GetType().Name})]");
            }
            return parts.Count == 0 ? null : string.Join(" ", parts) + " ";
        }

        static string HierarchyPath(Transform t)
        {
            string path = t.name;
            while ((t = t.parent) != null) path = t.name + "/" + path;
            return path;
        }

        // ---------------------------------------------------------------- GUI

        void OnGUI()
        {
            DrawStrip();

            var content = new Rect(0, StripHeight, position.width, position.height - StripHeight);
            EditorGUI.DrawRect(content, new Color(0.047f, 0.047f, 0.047f));

            var tab = Active;
            if (tab == null)
            {
                Centered(content, () =>
                {
                    GUILayout.Label("No topics open.", EditorStyles.whiteLabel);
                    if (GUILayout.Button("New Claude topic", GUILayout.Width(180))) NewClaudeTab();
                });
                return;
            }

            if (tab.naming) { DrawNaming(content, tab); return; }

            if (tab.processId == 0)
            {
                Centered(content, () =>
                {
                    GUILayout.Label(tab.error ?? (tab.kind == TabKind.Claude ? "Claude exited." : "PowerShell exited."),
                        EditorStyles.whiteLabel);
                    using (new GUILayout.HorizontalScope())
                    {
                        if (GUILayout.Button(tab.kind == TabKind.Claude ? "Resume" : "Restart", GUILayout.Width(100))) Launch(tab);
                        if (GUILayout.Button("Close tab", GUILayout.Width(100))) CloseTab(active);
                    }
                });
                return;
            }

            if (!tab.HasWindow)
            {
                GUI.Label(new Rect(8, StripHeight + 6, 400, 20), "Starting…", EditorStyles.whiteLabel);
                return;
            }

            if (Event.current.type == EventType.Repaint) Place(tab);
        }

        void DrawStrip()
        {
            using (new GUILayout.HorizontalScope(EditorStyles.toolbar, GUILayout.Height(StripHeight)))
            {
                for (int i = 0; i < tabs.Count; i++)
                {
                    var tab = tabs[i];
                    if (renaming == i)
                    {
                        GUI.SetNextControlName("cc-rename");
                        nameField = GUILayout.TextField(nameField, EditorStyles.toolbarTextField, GUILayout.Width(140));
                        if (focusNameField) { EditorGUI.FocusTextInControl("cc-rename"); focusNameField = false; }
                        var e = Event.current;
                        if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter))
                        {
                            if (!string.IsNullOrWhiteSpace(nameField)) tab.title = nameField.Trim();
                            renaming = -1;
                            e.Use();
                        }
                        else if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) { renaming = -1; e.Use(); }
                        continue;
                    }

                    string label = tab.naming ? "New topic" : string.IsNullOrEmpty(tab.title) ? "Claude" : tab.title;
                    if (tab.processId == 0 && !tab.naming) label += " (exited)";
                    var content = new GUIContent(label, tab.kind == TabKind.Claude ? $"Claude session {tab.sessionId}" : "PowerShell");
                    var rect = GUILayoutUtility.GetRect(content, EditorStyles.toolbarButton,
                        GUILayout.MaxWidth(180), GUILayout.ExpandWidth(false));
                    var ev = Event.current;
                    if (ev.type == EventType.MouseDown && rect.Contains(ev.mousePosition))
                    {
                        if (ev.button == 1) ShowTabMenu(i);
                        else if (ev.button == 2) CloseTab(i);
                        else if (ev.clickCount == 2) { renaming = i; nameField = tab.title; focusNameField = true; }
                        else Select(i);
                        ev.Use();
                        GUIUtility.ExitGUI();
                    }
                    if (ev.type == EventType.Repaint)
                        EditorStyles.toolbarButton.Draw(rect, content, false, false, i == active, false);
                }

                var plus = new GUIContent("+", "New tab");
                var plusRect = GUILayoutUtility.GetRect(plus, EditorStyles.toolbarDropDown, GUILayout.Width(32));
                if (EditorGUI.DropdownButton(plusRect, plus, FocusType.Passive, EditorStyles.toolbarDropDown))
                {
                    var menu = new GenericMenu();
                    menu.AddItem(new GUIContent("New Claude topic"), false, NewClaudeTab);
                    menu.AddItem(new GUIContent("New PowerShell"), false, NewPowerShellTab);
                    menu.DropDown(plusRect);
                }

                GUILayout.FlexibleSpace();

                using (new EditorGUI.DisabledScope(Active is not { HasWindow: true } && !ClaudeCodeComponentPicker.Active))
                {
                    var pick = new GUIContent(" Pick", EditorGUIUtility.IconContent("d_eyeDropper.Large").image,
                        "Eyedropper: click an object in the Scene view or Hierarchy, or a component in the Inspector, " +
                        "to type it into the active prompt. Esc or right-click cancels.");
                    bool picking = GUILayout.Toggle(ClaudeCodeComponentPicker.Active, pick, EditorStyles.toolbarButton,
                        GUILayout.Height(StripHeight - 1));
                    if (picking != ClaudeCodeComponentPicker.Active) ClaudeCodeComponentPicker.Toggle();
                }

                using (new EditorGUI.DisabledScope(Selection.objects.Length == 0 || Active is not { HasWindow: true }))
                {
                    if (GUILayout.Button(new GUIContent("Send selection", "Type the Unity selection into the active prompt"),
                            EditorStyles.toolbarButton))
                        SendSelection();
                }
            }
        }

        void DrawNaming(Rect content, Tab tab)
        {
            Centered(content, () =>
            {
                GUILayout.Label("Topic for this Claude session:", EditorStyles.whiteLabel);
                GUI.SetNextControlName("cc-topic");
                nameField = EditorGUILayout.TextField(nameField, GUILayout.Width(280));
                if (focusNameField) { EditorGUI.FocusTextInControl("cc-topic"); focusNameField = false; }
                var e = Event.current;
                bool enter = e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter);
                using (new GUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Start", GUILayout.Width(100)) || enter)
                    {
                        tab.title = string.IsNullOrWhiteSpace(nameField) ? $"Topic {tabs.IndexOf(tab) + 1}" : nameField.Trim();
                        tab.naming = false;
                        if (enter) e.Use();
                        Launch(tab);
                    }
                    if (GUILayout.Button("Cancel", GUILayout.Width(100))) CloseTab(tabs.IndexOf(tab));
                }
            });
        }

        void OnSelectionChange() => Repaint();

        static void Centered(Rect area, Action draw)
        {
            GUILayout.BeginArea(area);
            GUILayout.FlexibleSpace();
            using (new GUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                using (new GUILayout.VerticalScope()) draw();
                GUILayout.FlexibleSpace();
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndArea();
        }

        // ---------------------------------------------------------------- placement

        /// <summary>Puts the tab's console inside the Unity view (HWND) under this window, below the tab strip.</summary>
        void Place(Tab tab)
        {
            float ppp = EditorGUIUtility.pixelsPerPoint;
            Vector2 origin = GUIUtility.GUIToScreenPoint(new Vector2(0, StripHeight)) * ppp;
            int x = Mathf.RoundToInt(origin.x), y = Mathf.RoundToInt(origin.y);
            int w = Mathf.RoundToInt(position.width * ppp), h = Mathf.RoundToInt((position.height - StripHeight) * ppp);

            IntPtr view = FindHostView(x, y, w, h);
            if (view == IntPtr.Zero) return;

            if (GetParent(tab.Console) != view)
            {
                long parentStyle = GetWindowLongPtr(view, GWL_STYLE).ToInt64();
                if ((parentStyle & WS_CLIPCHILDREN) == 0)
                    SetWindowLongPtr(view, GWL_STYLE, new IntPtr(parentStyle | WS_CLIPCHILDREN));
                SetParent(tab.Console, view);
            }

            var pt = new POINT { X = x, Y = y };
            ScreenToClient(view, ref pt);
            SetWindowPos(tab.Console, HWND_TOP, pt.X, pt.Y, w, h, SWP_NOACTIVATE | SWP_FRAMECHANGED);
            UpdateVisibility();
        }

        /// <summary>Shows the active tab's console (once placed) while this window is visible; hides the rest.</summary>
        void UpdateVisibility()
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                var tab = tabs[i];
                if (!tab.HasWindow) continue;
                bool show = visible && i == active && renaming != i && GetParent(tab.Console) != IntPtr.Zero;
                ShowWindow(tab.Console, show ? SW_SHOWNA : SW_HIDE);
            }
        }

        /// <summary>
        /// The Unity window holding this EditorWindow: the smallest top-level window of this process whose client
        /// area contains the rect (the main window, or a floating one), then its child view under the rect.
        /// </summary>
        IntPtr FindHostView(int x, int y, int w, int h)
        {
            uint self = (uint)Process.GetCurrentProcess().Id;
            IntPtr best = IntPtr.Zero;
            long bestArea = long.MaxValue;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != self) return true;
                GetClientRect(hwnd, out RECT rc);
                var tl = new POINT { X = rc.Left, Y = rc.Top };
                ClientToScreen(hwnd, ref tl);
                int cw = rc.Right - rc.Left, ch = rc.Bottom - rc.Top;
                const int slack = 2;
                bool contains = x >= tl.X - slack && y >= tl.Y - slack &&
                                x + w <= tl.X + cw + slack && y + h <= tl.Y + ch + slack;
                long area = (long)cw * ch;
                if (contains && area < bestArea)
                {
                    best = hwnd;
                    bestArea = area;
                }
                return true;
            }, IntPtr.Zero);
            if (best == IntPtr.Zero) return IntPtr.Zero;

            // The view (Unity GUIView HWND) under the centre of the console area.
            var c = new POINT { X = x + w / 2, Y = y + h / 2 };
            ScreenToClient(best, ref c);
            IntPtr child = ChildWindowFromPointEx(best, c, CWP_SKIPINVISIBLE | CWP_SKIPTRANSPARENT);
            if (child == IntPtr.Zero || tabs.Any(t => t.consoleHandle == child.ToInt64())) return best;
            return child;
        }

        static void MakeChildStyle(IntPtr hwnd)
        {
            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            style &= ~(WS_CAPTION | WS_THICKFRAME | WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_POPUP);
            style |= WS_CHILD | WS_CLIPSIBLINGS;
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));

            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            ex &= ~WS_EX_APPWINDOW;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
        }

        static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

        // ---------------------------------------------------------------- Win32

        const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
        const long WS_CHILD = 0x40000000, WS_POPUP = 0x80000000, WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000,
            WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000,
            WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000, WS_EX_APPWINDOW = 0x00040000;
        const int SW_HIDE = 0, SW_SHOWNA = 8;
        const uint SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020;
        const uint CWP_SKIPINVISIBLE = 0x0001, CWP_SKIPTRANSPARENT = 0x0004;
        const uint WM_CHAR = 0x0102;
        static readonly IntPtr HWND_TOP = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public uint dwSize, cntUsage, th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        const uint TH32CS_SNAPPROCESS = 0x00000002;
        static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 entry);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb;
            public string lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

        const int STARTF_USESHOWWINDOW = 0x00000001;
        const uint CREATE_NEW_CONSOLE = 0x00000010;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
        static extern bool CreateProcess(string app, StringBuilder cmdLine, IntPtr procAttr, IntPtr threadAttr, bool inherit,
            uint flags, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);

        delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);
        [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hwnd, ref POINT pt);
        [DllImport("user32.dll")] static extern IntPtr ChildWindowFromPointEx(IntPtr parent, POINT pt, uint flags);
        [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
        [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr hwnd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hwnd);
        [DllImport("user32.dll")] static extern IntPtr GetFocus();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
        [DllImport("user32.dll")] static extern bool IsChild(IntPtr parent, IntPtr child);
        const int VK_LBUTTON = 0x01, VK_RBUTTON = 0x02, VK_MBUTTON = 0x04;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
