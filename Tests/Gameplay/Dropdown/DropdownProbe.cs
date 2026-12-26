// Await in a development player with a visible ordinary dropdown setting.
using System;
using Cysharp.Threading.Tasks;
using TMPro;
using YARG.Menu.Navigation;
using YARG.Input;
using YARG.Core.Input;

internal static class DropdownProbe
{
    public static async UniTask Run(TMP_Dropdown dropdown)
    {
        var navigator = Navigator.Instance;
        bool confirmed = false;
        var overlay = new NavigationScheme(new()
        {
            new NavigationScheme.Entry(MenuAction.Green, "Menu.Common.Confirm", () => confirmed = true)
        }, null);
        for (int i = 0; i < 10; i++)
        {
            RuntimeNavigatable.OpenDropdownList(dropdown);
            RuntimeNavigatable.OpenDropdownList(dropdown);
            var list = dropdown.transform.Find("Dropdown List");
            if (list.GetComponents<DropdownListCloseWatcher>().Length != 1)
                throw new Exception("Duplicate dropdown navigation");
            navigator.PushSchemeImmediate(overlay);
            dropdown.Hide();
            await UniTask.WaitUntil(() => list == null);
            confirmed = false;
            InputManager.OnMenuAction(MenuAction.Green, true);
            InputManager.OnMenuAction(MenuAction.Green, false);
            if (!confirmed) throw new Exception("Dropdown removed the foreground overlay");
            navigator.PopScheme();
        }
    }
}
