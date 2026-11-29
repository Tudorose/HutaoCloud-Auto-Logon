// Copyright (c) 2026 AzhC
// Licensed under the MIT license.

using HarmonyLib;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Snap.Hutao.Remastered.API.Model.Plugin;
using Snap.Hutao.Remastered.UI.Xaml.View.Page;

namespace HutaoCloudAutoLogon;

/// <summary>在宿主“插件设置”页加载后触发定制（官方 SDK 的 TestPlugin 同样用 Harmony 向宿主界面注入内容）。</summary>
[HarmonyPatch(typeof(PluginSettingPage), "LoadingOverride")]
internal static class PluginSettingPageLoadingPatch
{
    [HarmonyPostfix]
    private static void Postfix(PluginSettingPage __instance)
    {
        try
        {
            SettingsPageCustomizer.OnPageLoading(__instance);
        }
        catch (Exception)
        {
            // 定制失败绝不能影响宿主页面加载。
        }
    }
}

/// <summary>
/// 宿主的“插件设置”页对字符串设置一律使用明文 TextBox，没有密码控件。这里把本插件“密码”项的文本框
/// 替换为 PasswordBox + “显示密码”复选框，并在密码框正下方插入一行备注。
/// 所有逻辑都在 try/catch 内：任何失败都只是退回宿主原本的明文文本框。
/// </summary>
internal static class SettingsPageCustomizer
{
    private const string InjectedPanelName = "HutaoCloudAutoLogonPasswordPanel";
    private const string HarmonyId = "HutaoCloudAutoLogon.SettingsPage";
    private const int MaxAttempts = 500;

    private static readonly object SyncRoot = new();
    private static readonly List<TrackedPage> TrackedPages = [];
    private static Harmony? harmony;

    public static void Apply()
    {
        lock (SyncRoot)
        {
            if (harmony is not null)
            {
                return;
            }

            try
            {
                harmony = new Harmony(HarmonyId);
                harmony.PatchAll(typeof(SettingsPageCustomizer).Assembly);
            }
            catch (Exception)
            {
                harmony = null;
            }
        }
    }

    public static void Remove()
    {
        List<TrackedPage> pages;

        lock (SyncRoot)
        {
            try
            {
                harmony?.UnpatchAll();
            }
            catch (Exception)
            {
                // 卸载补丁失败不影响插件停止。
            }

            harmony = null;
            pages = [.. TrackedPages];
            TrackedPages.Clear();
        }

        foreach (TrackedPage tracked in pages)
        {
            try
            {
                tracked.Detach();
            }
            catch (Exception)
            {
                // 页面可能已销毁。
            }
        }
    }

    private static void Untrack(TrackedPage tracked)
    {
        lock (SyncRoot)
        {
            TrackedPages.Remove(tracked);
        }
    }

    internal static void OnPageLoading(PluginSettingPage page)
    {
        TrackedPage tracked = new(page);

        lock (SyncRoot)
        {
            if (harmony is null || TrackedPages.Any(item => item.Page == page))
            {
                return;
            }

            TrackedPages.Add(tracked);
        }

        tracked.Attach();
    }

    private sealed class TrackedPage
    {
        private readonly PluginSettingPage page;
        private bool busy;
        private bool detached;
        private int attempts;
        private readonly DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(60);

        public TrackedPage(PluginSettingPage page)
        {
            this.page = page;
        }

        public PluginSettingPage Page => page;

        public void Attach()
        {
            page.Loaded += OnLoaded;
            page.LayoutUpdated += OnLayoutUpdated;
        }

        public void Detach()
        {
            if (detached)
            {
                return;
            }

            detached = true;
            page.Loaded -= OnLoaded;
            page.LayoutUpdated -= OnLayoutUpdated;
            Untrack(this);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            TryCustomize();
        }

        private void OnLayoutUpdated(object? sender, object args)
        {
            TryCustomize();
        }

        private void TryCustomize()
        {
            if (busy || detached)
            {
                return;
            }

            busy = true;
            try
            {
                attempts++;

                // 列表项要等宿主完成布局才会生成，所以每次布局更新都试一次，直到找到密码项或达到上限。
                if (Customize(page) || attempts >= MaxAttempts || DateTimeOffset.UtcNow > deadline)
                {
                    Detach();
                }
            }
            catch (Exception)
            {
                if (attempts >= MaxAttempts || DateTimeOffset.UtcNow > deadline)
                {
                    Detach();
                }
            }
            finally
            {
                busy = false;
            }
        }
    }


    private sealed class PasswordState
    {
        public bool Suppress;
    }

    private static bool Customize(DependencyObject root)
    {
        EditableSettingItem? item = null;
        StackPanel? panel = null;
        TextBlock? description = null;

        Search(root, ref item, ref panel, ref description);

        if (item is null || panel is null)
        {
            return false;
        }

        Replace(panel, item, description);
        return true;
    }

    private static void Search(DependencyObject node, ref EditableSettingItem? item, ref StackPanel? panel, ref TextBlock? description)
    {
        FrameworkElement? element = node as FrameworkElement;

        if (item is null
            && element is not null
            && element.DataContext is EditableSettingItem candidate
            && string.Equals(candidate.Name, AutoLogonWorker.PasswordSettingName, StringComparison.Ordinal))
        {
            item = candidate;
        }

        if (item is not null
            && element is not null
            && ReferenceEquals(element.DataContext, item))
        {
            if (panel is null
                && node is StackPanel { Children.Count: > 0 } stackPanel
                && stackPanel.Children.Any(child => child is TextBox { Visibility: Visibility.Visible }))
            {
                panel = stackPanel;
            }

            if (description is null
                && node is TextBlock { Text: { } text } textBlock
                && string.Equals(text, item.Description, StringComparison.Ordinal))
            {
                description = textBlock;
            }

            if (panel is not null && description is not null)
            {
                return;
            }
        }

        int childCount = VisualTreeHelper.GetChildrenCount(node);
        for (int index = 0; index < childCount; index++)
        {
            Search(VisualTreeHelper.GetChild(node, index), ref item, ref panel, ref description);

            if (item is not null && panel is not null && description is not null)
            {
                return;
            }
        }
    }

    private static void Replace(StackPanel panel, EditableSettingItem item, TextBlock? description)
    {
        if (panel.Children.Any(child => child is FrameworkElement { Name: InjectedPanelName }))
        {
            return;
        }

        PasswordState state = new();

        PasswordBox box = new()
        {
            PlaceholderText = "请输入胡桃云密码",
            PasswordRevealMode = PasswordRevealMode.Hidden,
        };

        CheckBox reveal = new() { Content = "显示密码" };

        TextBlock note = new()
        {
            Text = AutoLogonWorker.PrivacyNotice,
            TextWrapping = TextWrapping.Wrap,
            Style = description?.Style,
            Foreground = description?.Foreground,
        };

        StackPanel injected = new() { Name = InjectedPanelName, Spacing = 4 };
        injected.Children.Add(box);
        injected.Children.Add(reveal);
        injected.Children.Add(note);

        box.PasswordChanged += (_, _) =>
        {
            if (!state.Suppress)
            {
                // 宿主“保存”按钮读取的是 EditableSettingItem.CurrentValue。
                item.CurrentValue = box.Password;
            }
        };

        reveal.Checked += (_, _) =>
        {
            box.PasswordRevealMode = PasswordRevealMode.Visible;

            // 框里还是占位符时，显示凭据管理器中真正的密码；用户正在输入新密码时保持不动。
            string? secret = SecretStore.TryGet();
            if (!string.IsNullOrEmpty(secret) && string.Equals(box.Password, AutoLogonWorker.PasswordPlaceholder, StringComparison.Ordinal))
            {
                state.Suppress = true;
                box.Password = secret;
                state.Suppress = false;
            }
        };

        reveal.Unchecked += (_, _) =>
        {
            box.PasswordRevealMode = PasswordRevealMode.Hidden;

            // 密码未被修改：恢复占位符，保证“保存”不会把明文写回设置文件。
            string? secret = SecretStore.TryGet();
            if (!string.IsNullOrEmpty(secret) && string.Equals(box.Password, secret, StringComparison.Ordinal))
            {
                state.Suppress = true;
                box.Password = AutoLogonWorker.PasswordPlaceholder;
                state.Suppress = false;
                item.CurrentValue = AutoLogonWorker.PasswordPlaceholder;
            }
        };

        int index = -1;
        for (int i = 0; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] is TextBox { Visibility: Visibility.Visible } original)
            {
                state.Suppress = true;
                box.Password = original.Text;
                state.Suppress = false;
                index = i;
                break;
            }
        }

        if (index >= 0)
        {
            panel.Children.RemoveAt(index);
        }

        panel.Children.Insert(Math.Max(index, 0), injected);

        // 备注已移到密码框正下方，上面的描述只保留用法说明。
        if (description is not null)
        {
            description.Text = AutoLogonWorker.PasswordUsageHint;
        }
    }
}
