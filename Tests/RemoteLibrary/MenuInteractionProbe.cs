// Compile into a disposable development player and await Run() from the idle
// main menu with a fresh English profile and bundled Fretformer 3 enabled.
// No model installation, media downloads or live provider responses required.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using TMPro;
using YARG.Core.Input;
using YARG.Input;
using YARG.Menu;
using YARG.Menu.MusicLibrary;
using YARG.Menu.Navigation;
using YARG.Menu.Persistent;
using YARG.Menu.Settings;
using YARG.RemoteLibrary;

internal static class MenuInteractionProbe
{
    private static NavigationGroup Group => NavigationGroup.CurrentNavigationGroup;
    private static bool Dialog => DialogManager.Instance.IsDialogShowing;
    private static void Check(bool value, string label)
    {
        if (!value) throw new Exception("Menu probe failed: " + label);
    }

    private static void Tap(MenuAction action)
    {
        InputManager.OnMenuAction(action, true);
        InputManager.OnMenuAction(action, false);
    }

    private static void Move(int index)
    {
        var group = Group;
        for (int i = 0; group.SelectedIndex != index && i < group.Count; i++)
            Tap(group.SelectedIndex > index ? MenuAction.Up : MenuAction.Down);
        Check(group == Group && group.SelectedIndex == index, "move to " + index);
    }

    private static void Pick(int index)
    {
        Move(index);
        Tap(MenuAction.Green);
    }

    public static async UniTask Run(Func<UniTask> pressEnter = null)
    {
        var menu = SettingsMenu.Instance;
        menu.gameObject.SetActive(true);
        menu.SelectSection("SongManager", "RemoteCharting");
        await UniTask.NextFrame();
        Tap(MenuAction.Green);
        var rows = Group;
        Check(rows.Count == 18, "fresh Autochart settings");
        for (int i = 0; i < rows.Count; i++) Move(i);
        Move(6);
        var heading = (TMP_Text)typeof(SettingsMenu).GetField("_settingName",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(menu);
        Check(heading.text == "Inference device", "runtime dropdown caption in sidebar");
        for (int i = 0; i < 10; i++)
        {
            Pick(0);
            Check(Dialog, "plugin menu");
            Move(Group.Count - 1);
            Tap(MenuAction.Red);
            Check(!Dialog && Group == rows && rows.SelectedIndex == 0, "restore plugin row");
        }
        Pick(2);
        await UniTask.NextFrame();
        Check(Group == rows && rows.SelectedIndex == 2, "difficulty toggle");
        Pick(2);
        await UniTask.NextFrame();
        foreach (int index in new[] { 6, 11, 12 })
        {
            Pick(index);
            Tap(MenuAction.Down);
            Tap(MenuAction.Red);
            await UniTask.Delay(300);
            Check(rows.SelectedIndex == index && Group == rows, "dropdown cancel");
            Pick(index);
            Tap(MenuAction.Down);
            Tap(MenuAction.Green);
            await UniTask.Delay(300);
            Check(rows.SelectedIndex == index && Group == rows, "dropdown confirm");
        }
        Pick(7);
        Pick(3);
        Pick(5);
        Pick(3);
        Pick(0);
        Check(RemoteLibraryRuntime.Instance.Settings.Generation.Seed == 42, "controller seed");
        await UniTask.NextFrame();
        Pick(8);
        Check(Dialog && Group.Count == 15, "advanced options");
        for (int i = 0; i < 10; i++)
        {
            Pick(i);
            Move(Group.Count - 1);
            Tap(MenuAction.Red);
            Check(Dialog && Group.SelectedIndex == i, "nested return " + i);
            Pick(i);
            Pick(1);
            Check(Dialog && Group.SelectedIndex == i, "nested apply " + i);
        }
        Pick(1);
        Pick(Group.Count - 2);
        Pick(1);
        Pick(11);
        Pick(8);
        Pick(0);
        Check(RemoteLibraryRuntime.Instance.Settings.Generation.Autochart.Temperature == .7, "custom decimal");
        foreach (int index in new[] { 10, 11, 11, 12, 13 }) Pick(index);
        Tap(MenuAction.Red);
        Check(!Dialog && Group == rows && rows.SelectedIndex == 8, "restore advanced row");
        Pick(10);
        Check(Dialog && Group.SelectedIndex == 1, "safe license prompt");
        Tap(MenuAction.Red);
        Check(!Dialog && Group == rows, "cancel license");
        menu.gameObject.SetActive(false);
        MenuManager.Instance.PushMenu(MenuManager.Menu.MusicLibrary);
        await UniTask.Delay(500);
        var library = UnityEngine.Object.FindFirstObjectByType<MusicLibraryMenu>();
        await Search(library, pressEnter);
    }

    private static async UniTask Search(MusicLibraryMenu library, Func<UniTask> pressEnter)
    {
        FieldInfo Field(string name) => typeof(MusicLibraryMenu).GetField(name,
            BindingFlags.NonPublic | BindingFlags.Instance);
        library.OpenRemoteLibrary();
        await UniTask.NextFrame();
        var search = (SongSearchingField) Field("_searchField").GetValue(library);
        var input = search.GetComponentInChildren<TMP_InputField>();
        var tracks = (List<RemoteTrack>) Field("_remoteTracks").GetValue(library);
        void Results()
        {
            ((CancellationTokenSource) Field("_remoteSearchCancellation").GetValue(library)).Cancel();
            Field("_remoteMessage").SetValue(library, "");
            tracks.Add(new RemoteTrack { Title = "First", VideoId = "aaaaaaaaaaa" });
            tracks.Add(new RemoteTrack { Title = "Second", VideoId = "bbbbbbbbbbb" });
            Field("_selectFirstRemoteResult").SetValue(library, true);
            Field("_remoteDirty").SetValue(library, 1);
        }
        search.Focus();
        input.text = "discarded";
        var first = (CancellationTokenSource) Field("_remoteSearchCancellation").GetValue(library);
        input.text = "fixture";
        var current = (CancellationTokenSource) Field("_remoteSearchCancellation").GetValue(library);
        Check(first.IsCancellationRequested && current != first && !current.IsCancellationRequested,
            "only the newest query owns the debounce");
        Results();
        await UniTask.NextFrame();
        if (pressEnter != null)
        {
            library.SelectedIndex = 1;
            await pressEnter();
            Check(!Dialog && !input.isFocused && library.SelectedIndex == 0, "Enter submits");
            await pressEnter();
            Check(Dialog, "second Enter activates");
            DialogManager.Instance.ClearDialog();
            await UniTask.NextFrame();
            search.Focus();
            await UniTask.NextFrame();
        }
        library.SelectedIndex = 1;
        Tap(MenuAction.Green);
        input.onSubmit.Invoke(input.text);
        Check(!Dialog && !input.isFocused && library.SelectedIndex == 0, "submit existing results once");
        await UniTask.NextFrame();
        Tap(MenuAction.Green);
        Check(Dialog, "distinct Green activates");
        DialogManager.Instance.ClearDialog();
        search.Focus();
        input.text = "replacement";
        Check(tracks.Count == 0, "discard previous results");
        input.onSubmit.Invoke(input.text);
        Tap(MenuAction.Green);
        await UniTask.NextFrame();
        Tap(MenuAction.Green);
        Check(!Dialog && library.CurrentSelection is RemoteLibraryViewType { Track: null }, "pending");
        Results();
        await UniTask.NextFrame();
        Check(library.CurrentSelection is RemoteLibraryViewType { Track: { Title: "First" } }, "first async result");
        var row = (RemoteLibraryViewType) library.CurrentSelection;
        Check(YARG.Localization.Localize.Key(row.ActionLabel) == "Import song" && row.ActionLabel != "Import song",
            "remote action uses the localized navigation label");
        search.Focus();
        input.text = "";
        Tap(MenuAction.Green);
        await UniTask.NextFrame();
        Tap(MenuAction.Green);
        Check(!Dialog && !input.isFocused && tracks.Count == 0, "empty submission");
        Check(Field("_remoteSearchCancellation").GetValue(library) == null, "no search retained after clearing");
    }
}
