using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace DelanordSquares.ClaudeCode
{
    /// <summary>
    /// Eyedropper for components: while active, clicking an object in the Scene view or Hierarchy opens a menu of its
    /// components, and clicking a component in the Inspector picks it directly. The pick is typed into the active
    /// Claude tab's prompt. Esc or right-click cancels. See Docs/ClaudeCodeWindow.md.
    /// </summary>
    static class ClaudeCodeComponentPicker
    {
        public static bool Active { get; private set; }

        static GameObject hovered;
        static readonly List<(VisualElement root, EventCallback<PointerDownEvent> down, EventCallback<PointerUpEvent> up)> inspectors = new();
        static readonly List<VisualElement> outlined = new();
        static bool swallowPointerUp;

        static readonly Color Orange = new(0.85f, 0.47f, 0.34f); // Claude orange

        public static void Toggle()
        {
            if (Active) Stop();
            else Start();
        }

        public static void Start()
        {
            if (Active) return;
            Active = true;
            hovered = null;
            SceneView.duringSceneGui += OnSceneGUI;
            EditorApplication.hierarchyWindowItemOnGUI += OnHierarchyItem;
            HookInspectors();
            RepaintAll();
        }

        public static void Stop()
        {
            if (!Active) return;
            Active = false;
            hovered = null;
            SceneView.duringSceneGui -= OnSceneGUI;
            EditorApplication.hierarchyWindowItemOnGUI -= OnHierarchyItem;
            UnhookInspectors();
            RepaintAll();
        }

        static void Pick(string text)
        {
            Stop();
            ClaudeCodeConsoleWindow.SendText(text);
        }

        static bool HandleCancel(Event e)
        {
            if ((e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape) ||
                (e.type == EventType.MouseDown && e.button == 1))
            {
                e.Use();
                Stop();
                return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- Scene view

        static void OnSceneGUI(SceneView view)
        {
            var e = Event.current;
            if (HandleCancel(e)) return;

            // Take the default control so clicks don't select or start a drag rectangle.
            int id = GUIUtility.GetControlID(FocusType.Passive);
            if (e.type == EventType.Layout) HandleUtility.AddDefaultControl(id);

            if (e.type == EventType.MouseMove || e.type == EventType.MouseDown || e.type == EventType.MouseDrag)
            {
                var go = HandleUtility.PickGameObject(e.mousePosition, false);
                if (go != hovered) { hovered = go; view.Repaint(); }
            }

            if (e.type == EventType.MouseDown && e.button == 0)
            {
                e.Use();
                if (hovered) ShowComponentMenu(hovered);
                return;
            }

            if (e.type != EventType.Repaint) return;

            if (hovered && TryGetBounds(hovered, out var bounds))
            {
                using (new Handles.DrawingScope(Orange))
                    Handles.DrawWireCube(bounds.center, bounds.size);
            }

            Handles.BeginGUI();
            EditorGUIUtility.AddCursorRect(new Rect(0, 0, view.position.width, view.position.height), MouseCursor.ArrowPlus);
            string label = hovered ? hovered.name : "Pick an object (Esc to cancel)";
            var content = new GUIContent(label);
            var size = EditorStyles.helpBox.CalcSize(content);
            GUI.Label(new Rect(e.mousePosition.x + 16, e.mousePosition.y + 16, size.x + 4, size.y), content, EditorStyles.helpBox);
            Handles.EndGUI();
        }

        static bool TryGetBounds(GameObject go, out Bounds bounds)
        {
            var renderers = go.GetComponents<Renderer>();
            if (renderers.Length == 0) renderers = go.GetComponentsInChildren<Renderer>();
            bounds = default;
            if (renderers.Length == 0) return false;
            bounds = renderers[0].bounds;
            foreach (var r in renderers.Skip(1)) bounds.Encapsulate(r.bounds);
            return true;
        }

        // ---------------------------------------------------------------- Hierarchy

        static void OnHierarchyItem(int instanceId, Rect selectionRect)
        {
            var e = Event.current;
            if (HandleCancel(e)) return;

            var row = new Rect(0, selectionRect.y, selectionRect.xMax, selectionRect.height);
            EditorGUIUtility.AddCursorRect(row, MouseCursor.ArrowPlus);
            bool over = row.Contains(e.mousePosition);

            if (over && e.type == EventType.Repaint)
            {
                var r = selectionRect;
                EditorGUI.DrawRect(new Rect(r.x, r.yMax - 1, r.width, 1), Orange);
                EditorGUI.DrawRect(new Rect(r.x, r.y, r.width, 1), Orange);
            }

            if (over && e.type == EventType.MouseDown && e.button == 0)
            {
                e.Use();
#pragma warning disable CS0618 // the hierarchy callback still hands out an int id
                if (EditorUtility.InstanceIDToObject(instanceId) is GameObject go) ShowComponentMenu(go);
#pragma warning restore CS0618
            }
        }

        // ---------------------------------------------------------------- Inspector

        static readonly Type InspectorWindowType = typeof(EditorWindow).Assembly.GetType("UnityEditor.InspectorWindow");
        static readonly Type EditorElementType = typeof(EditorWindow).Assembly.GetType("UnityEditor.UIElements.EditorElement");
        static readonly PropertyInfo EditorElementEditor =
            EditorElementType?.GetProperty("editor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        /// <summary>
        /// Each component in the Inspector is an EditorElement holding its Editor; a click anywhere in one picks its
        /// target. Clicks are caught on the way down so the Inspector doesn't fold or select anything.
        /// </summary>
        static void HookInspectors()
        {
            if (InspectorWindowType == null || EditorElementEditor == null) return;
            foreach (EditorWindow w in Resources.FindObjectsOfTypeAll(InspectorWindowType))
            {
                var root = w.rootVisualElement;
                EventCallback<PointerDownEvent> down = OnInspectorPointerDown;
                EventCallback<PointerUpEvent> up = OnInspectorPointerUp;
                root.RegisterCallback(down, TrickleDown.TrickleDown);
                root.RegisterCallback(up, TrickleDown.TrickleDown);
                inspectors.Add((root, down, up));

                // Outline the component headers.
                root.Query<IMGUIContainer>().Where(c => c.name.EndsWith("Header") && c.parent?.GetType() == EditorElementType)
                    .ForEach(h =>
                    {
                        outlined.Add(h);
                        SetBorder(h, Orange, 1);
                    });
            }
        }

        static void UnhookInspectors()
        {
            foreach (var (root, down, up) in inspectors)
            {
                root.UnregisterCallback(down, TrickleDown.TrickleDown);
                root.UnregisterCallback(up, TrickleDown.TrickleDown);
            }
            inspectors.Clear();
            foreach (var header in outlined) ClearBorder(header);
            outlined.Clear();
        }

        static void OnInspectorPointerDown(PointerDownEvent evt)
        {
            if (evt.button == 1) { Stop(); StopEvent(evt); swallowPointerUp = true; return; }
            if (evt.button != 0) return;

            for (var v = evt.target as VisualElement; v != null; v = v.parent)
            {
                if (v.GetType() != EditorElementType) continue;
                var editor = EditorElementEditor.GetValue(v) as UnityEditor.Editor;
                var target = editor ? editor.target : null;
                StopEvent(evt);
                swallowPointerUp = true;
                if (target is Component c) EditorApplication.delayCall += () => Pick(ComponentText(c));
                else if (target is GameObject go) EditorApplication.delayCall += () => Pick(GameObjectText(go));
                return;
            }
        }

        static void OnInspectorPointerUp(PointerUpEvent evt)
        {
            if (!swallowPointerUp) return;
            swallowPointerUp = false;
            StopEvent(evt);
        }

        static void StopEvent(EventBase evt)
        {
            evt.StopImmediatePropagation();
            (evt.target as VisualElement)?.focusController?.IgnoreEvent(evt);
        }

        static void SetBorder(VisualElement v, Color color, float width)
        {
            v.style.borderTopColor = v.style.borderBottomColor = v.style.borderLeftColor = v.style.borderRightColor = color;
            v.style.borderTopWidth = v.style.borderBottomWidth = v.style.borderLeftWidth = v.style.borderRightWidth = width;
        }

        static void ClearBorder(VisualElement v)
        {
            v.style.borderTopColor = v.style.borderBottomColor = v.style.borderLeftColor = v.style.borderRightColor = StyleKeyword.Null;
            v.style.borderTopWidth = v.style.borderBottomWidth = v.style.borderLeftWidth = v.style.borderRightWidth = StyleKeyword.Null;
        }

        // ---------------------------------------------------------------- menu and text

        static void ShowComponentMenu(GameObject go)
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent("Whole GameObject"), false, () => Pick(GameObjectText(go)));
            menu.AddSeparator("");
            var counts = new Dictionary<string, int>();
            foreach (var c in go.GetComponents<Component>())
            {
                string name = c ? ObjectNames.NicifyVariableName(c.GetType().Name) : "Missing script";
                counts[name] = counts.TryGetValue(name, out int n) ? n + 1 : 1;
                string label = counts[name] > 1 ? $"{name} ({counts[name]})" : name;
                if (c) menu.AddItem(new GUIContent(label), false, () => Pick(ComponentText(c)));
                else menu.AddDisabledItem(new GUIContent(label));
            }
            menu.ShowAsContext();
        }

        /// <summary>[Rigidbody on 'Root/Hand' in scene 'Gameplay'] plus @script path for project scripts.</summary>
        internal static string ComponentText(Component c)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"[{c.GetType().Name} on '{HierarchyPath(c.transform)}' {Location(c.gameObject)}]");
            if (c is MonoBehaviour mb)
            {
                string path = AssetDatabase.GetAssetPath(MonoScript.FromMonoBehaviour(mb));
                if (!string.IsNullOrEmpty(path) && path.StartsWith("Assets/"))
                    sb.Append(' ').Append(path.Contains(' ') ? $"@\"{path}\"" : "@" + path);
            }
            return sb.Append(' ').ToString();
        }

        internal static string GameObjectText(GameObject go)
        {
            var comps = go.GetComponents<Component>().Select(c => c ? c.GetType().Name : "Missing");
            return $"[GameObject '{HierarchyPath(go.transform)}' {Location(go)} ({string.Join(", ", comps)})] ";
        }

        /// <summary>in scene 'X', in prefab 'Assets/...' (asset or Prefab Mode).</summary>
        static string Location(GameObject go)
        {
            string assetPath = AssetDatabase.GetAssetPath(go);
            if (string.IsNullOrEmpty(assetPath)) assetPath = PrefabStageUtility.GetPrefabStage(go)?.assetPath;
            return string.IsNullOrEmpty(assetPath) ? $"in scene '{go.scene.name}'" : $"in prefab '{assetPath}'";
        }

        static string HierarchyPath(Transform t)
        {
            string path = t.name;
            while ((t = t.parent) != null) path = t.name + "/" + path;
            return path;
        }

        static void RepaintAll()
        {
            SceneView.RepaintAll();
            EditorApplication.RepaintHierarchyWindow();
            if (InspectorWindowType != null)
                foreach (EditorWindow w in Resources.FindObjectsOfTypeAll(InspectorWindowType)) w.Repaint();
            foreach (var w in Resources.FindObjectsOfTypeAll<ClaudeCodeConsoleWindow>()) w.Repaint();
        }
    }
}
