// Compile into a disposable player. Call from the idle, foreground Local library.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using YARG.Core.Input;
using YARG.Input;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;

namespace YARG.Menu.MusicLibrary
{
    public partial class MusicLibraryMenu
    {
        internal void ProbeSourceNavigation()
        {
            var nav = Navigator.Instance;
            var stack = (Stack<NavigationScheme>) typeof(Navigator)
                .GetField("_schemeStack", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(nav);
            int depth = stack.Count;
            void AssertSource(bool remote)
            {
                bool video = stack.Peek().Entries.Any(e => e.Action == MenuAction.Blue &&
                    e.LocalizationKey == "Menu.MusicLibrary.VideoOptions");
                if (stack.Count != depth || _remoteSource != remote || video != remote)
                    throw new Exception("Library and navigation source disagree");
            }

            AssertSource(false);
            SwitchLibrarySource();
            AssertSource(true);
            InputManager.OnMenuAction(MenuAction.Red, true);
            InputManager.OnMenuAction(MenuAction.Red, false);
            AssertSource(false);

            var owner = stack.Peek();
            var dialogs = DialogManager.Instance;
            dialogs.ShowMessage("Test", "Test");
            var dropdown = new NavigationScheme(new(), null);
            nav.PushSchemeImmediate(dropdown);
            dialogs.ClearDialog();
            if (!ReferenceEquals(stack.Peek(), dropdown))
                throw new Exception("Closing the dialog removed the dropdown");
            nav.RemoveScheme(dropdown);
            if (stack.Count != depth || !ReferenceEquals(stack.Peek(), owner))
                throw new Exception("Orphaned dialog");
        }
    }
}
