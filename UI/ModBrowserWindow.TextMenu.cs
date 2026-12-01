using System.Collections.Generic;
using UnityEngine;

namespace InGameModBrowser.UI
{
    /// <summary>
    /// Cut / Copy / Paste / Clear menu for the window's text boxes. Unity's text boxes have no menu of their own,
    /// and on Steam Deck there's no Ctrl+V without a keyboard. Opens on right-click, or on a long press (touchscreen).
    /// </summary>
    public partial class ModBrowserWindow
    {
        private const float MenuItemHeight = 26f, MenuWidth = 130f, LongPressSeconds = 0.6f;
        private static readonly string[] TextMenuItems = { "Cut", "Copy", "Paste", "Clear" };
        private static readonly string[] PasswordMenuItems = { "Paste", "Clear" };

        private class TextMenuState
        {
            public string Key;
            public Vector2 ScreenPos;
            public bool Password;
            public int SelStart, SelEnd;
            public TextEditor Editor;
            public int EditorId;
        }

        private class PressState
        {
            public string Key;
            public float Time;
            public Vector2 Pos;
        }

        private readonly Dictionary<string, Rect> _textFieldRects = new Dictionary<string, Rect>();
        private TextMenuState _textMenu;   // open menu
        private TextMenuState _textAction; // chosen item, applied the next time its text box draws
        private string _textActionItem;
        private PressState _press;
        private string _deckResultKey, _deckResultText;

        private string MenuTextField(string key, string value, params GUILayoutOption[] options) =>
            MenuTextField(key, value, -1, false, options);

        private string MenuTextField(string key, string value, int maxLength, params GUILayoutOption[] options) =>
            MenuTextField(key, value, maxLength, false, options);

        private string MenuPasswordField(string key, string value, params GUILayoutOption[] options) =>
            MenuTextField(key, value, -1, true, options);

        private string MenuTextField(string key, string value, int maxLength, bool password, GUILayoutOption[] options)
        {
            value = value ?? "";
            if (_deckResultKey == key)
            {
                // Text typed in Steam's keyboard (Steam Deck): it replaces the box's text.
                value = (_deckResultText ?? "").Replace("\r", "").Replace("\n", " ");
                if (password) value = value.Trim();
                if (maxLength >= 0 && value.Length > maxLength) value = value.Substring(0, maxLength);
                _deckResultKey = null;
                _deckResultText = null;
                GUI.changed = true;
                if (GUIUtility.keyboardControl != 0 &&
                    GUIUtility.GetStateObject(typeof(TextEditor), GUIUtility.keyboardControl) is TextEditor deckEditor &&
                    _textFieldRects.TryGetValue(key, out var deckRect) &&
                    Mathf.Abs(deckEditor.position.x - deckRect.x) < 1f && Mathf.Abs(deckEditor.position.y - deckRect.y) < 1f)
                {
                    deckEditor.text = value;
                    deckEditor.cursorIndex = deckEditor.selectIndex = value.Length;
                }
            }
            if (_textAction != null && _textAction.Key == key)
            {
                value = ApplyTextAction(_textAction, _textActionItem, value, maxLength);
                _textAction = null;
                GUI.changed = true;
            }

            var e = Event.current;
            _textFieldRects.TryGetValue(key, out var rect);
            var inside = rect.width > 0 && rect.Contains(e.mousePosition);
            var openMenu = false;

            if (e.type == EventType.MouseDown && inside && e.button == 1)
            {
                openMenu = true;
            }
            else if (e.type == EventType.MouseDown && inside && e.button == 0)
            {
                _press = new PressState { Key = key, Time = Time.realtimeSinceStartup, Pos = e.mousePosition };
                if (SteamDeckKeyboard.Enabled)
                {
                    var current = value;
                    SteamDeckKeyboard.Open(password ? "Nexus Mods API key" : "Type here", password ? "" : current, password, maxLength,
                        text => { _deckResultKey = key; _deckResultText = text; });
                }
            }
            else if (_press != null && _press.Key == key &&
                     (e.type == EventType.MouseUp || (e.type == EventType.MouseDrag && (e.mousePosition - _press.Pos).sqrMagnitude > 100f)))
            {
                _press = null;
            }

            // A right-click shouldn't move the cursor or lose the selection, so open the menu before the box sees it.
            if (openMenu)
            {
                OpenTextMenu(key, rect, value, password, e.mousePosition);
                e.Use();
            }

            var result = password
                ? GUILayout.PasswordField(value, '•', maxLength, options)
                : GUILayout.TextField(value, maxLength, options);

            if (e.type == EventType.Repaint)
            {
                _textFieldRects[key] = GUILayoutUtility.GetLastRect();
                if (_press != null && _press.Key == key && Time.realtimeSinceStartup - _press.Time >= LongPressSeconds)
                {
                    OpenTextMenu(key, _textFieldRects[key], result, password, _press.Pos);
                    _press = null;
                }
            }
            return result;
        }

        private void OpenTextMenu(string key, Rect rect, string value, bool password, Vector2 guiPos)
        {
            var menu = new TextMenuState
            {
                Key = key,
                ScreenPos = GUIUtility.GUIToScreenPoint(guiPos),
                Password = password,
                SelStart = value.Length,
                SelEnd = value.Length,
            };

            // If this box has the keyboard focus, keep its selection so Copy / Cut / Paste act on it.
            var id = GUIUtility.keyboardControl;
            if (id != 0 && GUIUtility.GetStateObject(typeof(TextEditor), id) is TextEditor editor &&
                Mathf.Abs(editor.position.x - rect.x) < 1f && Mathf.Abs(editor.position.y - rect.y) < 1f)
            {
                menu.SelStart = Mathf.Clamp(Mathf.Min(editor.cursorIndex, editor.selectIndex), 0, value.Length);
                menu.SelEnd = Mathf.Clamp(Mathf.Max(editor.cursorIndex, editor.selectIndex), 0, value.Length);
                menu.Editor = editor;
                menu.EditorId = id;
            }
            _textMenu = menu;
        }

        private static string ApplyTextAction(TextMenuState menu, string item, string value, int maxLength)
        {
            var start = Mathf.Clamp(menu.SelStart, 0, value.Length);
            var end = Mathf.Clamp(menu.SelEnd, start, value.Length);
            if (start == end && item != "Paste") { start = 0; end = value.Length; } // nothing selected: the whole text
            var cursor = start;

            switch (item)
            {
                case "Copy":
                    if (!menu.Password) GUIUtility.systemCopyBuffer = value.Substring(start, end - start);
                    return value;
                case "Cut":
                    if (menu.Password) return value;
                    GUIUtility.systemCopyBuffer = value.Substring(start, end - start);
                    value = value.Remove(start, end - start);
                    break;
                case "Paste":
                    var clip = (GUIUtility.systemCopyBuffer ?? "").Replace("\r", "").Replace("\n", " ");
                    if (menu.Password) clip = clip.Trim();
                    value = value.Remove(start, end - start).Insert(start, clip);
                    if (maxLength >= 0 && value.Length > maxLength) value = value.Substring(0, maxLength);
                    cursor = Mathf.Min(start + clip.Length, value.Length);
                    break;
                case "Clear":
                    value = "";
                    cursor = 0;
                    break;
            }

            if (menu.Editor != null && GUIUtility.keyboardControl == menu.EditorId)
            {
                menu.Editor.text = value; // password boxes are only masked while drawing
                menu.Editor.cursorIndex = menu.Editor.selectIndex = cursor;
            }
            return value;
        }

        /// <summary>Call first thing in the window: clicks on the open menu must win over the controls under it.</summary>
        private void HandleTextMenuInput()
        {
            var e = Event.current;
            if (_textMenu == null) return;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.Escape)
            {
                _textMenu = null;
                e.Use();
                return;
            }
            if (e.type != EventType.MouseDown) return;

            var r = TextMenuRect(out var items);
            if (r.Contains(e.mousePosition))
            {
                var i = Mathf.FloorToInt((e.mousePosition.y - r.y - 4f) / MenuItemHeight);
                if (i >= 0 && i < items.Length)
                {
                    _textAction = _textMenu;
                    _textActionItem = items[i];
                }
                _textMenu = null;
                e.Use();
            }
            else
            {
                _textMenu = null; // a click elsewhere closes it and still does what it was meant to
            }
        }

        /// <summary>Call last in the window, so the menu draws on top.</summary>
        private void DrawTextMenu()
        {
            if (_textMenu == null || Event.current.type != EventType.Repaint) return;
            var r = TextMenuRect(out var items);
            GUI.skin.box.Draw(r, GUIContent.none, false, false, false, false);
            var mouse = Event.current.mousePosition;
            for (var i = 0; i < items.Length; i++)
            {
                var item = new Rect(r.x + 4f, r.y + 4f + i * MenuItemHeight, r.width - 8f, MenuItemHeight - 2f);
                GUI.skin.button.Draw(item, new GUIContent(items[i]), item.Contains(mouse), false, false, false);
            }
        }

        private Rect TextMenuRect(out string[] items)
        {
            items = _textMenu.Password ? PasswordMenuItems : TextMenuItems;
            var pos = GUIUtility.ScreenToGUIPoint(_textMenu.ScreenPos);
            var height = items.Length * MenuItemHeight + 8f;
            pos.x = Mathf.Clamp(pos.x, 0f, Mathf.Max(0f, _rect.width - MenuWidth));
            pos.y = Mathf.Clamp(pos.y, 0f, Mathf.Max(0f, _rect.height - height));
            return new Rect(pos.x, pos.y, MenuWidth, height);
        }
    }
}
