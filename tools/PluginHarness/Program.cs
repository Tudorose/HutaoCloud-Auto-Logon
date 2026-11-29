using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using CommunityToolkit.Mvvm.Messaging;
using HarmonyLib;
using Snap.Hutao.Remastered.API.Annotation;
using Snap.Hutao.Remastered.API.Model;
using Snap.Hutao.Remastered.API.Model.Plugin;
using Snap.Hutao.Remastered.Service.Hutao;
using Snap.Hutao.Remastered.Service.Notification;
using Snap.Hutao.Remastered.Service.Plugin;
using Snap.Hutao.Remastered.UI.Xaml.View.Page;

// 在宿主进程之外复现宿主的插件加载流程（PluginService.LoadPluginAsyncCore + PluginAssemblyLoader.Load）：
// 解包 → 宿主的可回收 ALC → 找 [PluginMain] 类型 → 无参构造 → OnLoad/OnEnable/OnDisable。
// 服务提供器用最小替身代替：设置服务为内存实现，HutaoUserOptions 为未初始化对象（本装置不触发登录）。
internal static class Program
{
    private const string HostDirectory = @"C:\Program Files\Snap.Hutao.Remastered";
    private const string PluginId = "HutaoCloudAutoLogon";
    private const string Placeholder = "••••••••";
    private static int failures;

    private static int Main(string[] args)
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            string path = Path.Combine(HostDirectory, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };

        try
        {
            return Run(args[0], args[1]);
        }
        catch (Exception ex)
        {
            Console.WriteLine("FATAL: " + ex);
            return 2;
        }
    }

    private static int Run(string package, string scratch)
    {
        string pluginDirectory = Path.Combine(scratch, PluginId);
        if (Directory.Exists(pluginDirectory))
        {
            Directory.Delete(pluginDirectory, true);
        }

        ZipFile.ExtractToDirectory(package, pluginDirectory);
        Check("package root has {0}.dll / manifest.json / icon.png",
            File.Exists(Path.Combine(pluginDirectory, PluginId + ".dll")) &&
            File.Exists(Path.Combine(pluginDirectory, "manifest.json")) &&
            File.Exists(Path.Combine(pluginDirectory, "icon.png")));

        // 1. 与宿主完全相同的加载方式
        PluginAssemblyLoadContext context = new(PluginId, pluginDirectory);
        Assembly assembly = context.LoadPluginAssembly(PluginId);
        Type? pluginType = assembly.GetTypes().SingleOrDefault(t =>
            t.GetCustomAttribute<PluginMainAttribute>() is not null && typeof(HutaoPlugin).IsAssignableFrom(t));
        Check("entry type carries [PluginMain] and derives from the host's HutaoPlugin", pluginType is not null);
        HutaoPlugin plugin = (HutaoPlugin)Activator.CreateInstance(pluginType!)!;
        Check("public parameterless constructor invoked", plugin.Manifest is not null);

        FakePluginService pluginService = new();
        WeakReferenceMessenger messenger = new();
        List<string> messages = [];
        messenger.Register<InfoBarMessage>(new(), (_, message) => { lock (messages) messages.Add($"{message.Title}|{message.Message}"); });
        HutaoUserOptions userOptions = (HutaoUserOptions)RuntimeHelpers.GetUninitializedObject(typeof(HutaoUserOptions));

        plugin.OnLoad(new PluginContext(new FakeServiceProvider(type =>
            type == typeof(IPluginService) ? pluginService :
            type == typeof(IMessenger) ? messenger :
            type == typeof(HutaoUserOptions) ? userOptions : null)));
        Check("settings are exactly account + password, in page order", string.Join("|", pluginService.Settings.Order) is "账号|密码");
        Check("password description carries the required notice",
            pluginService.Settings.Descriptions["密码"].Contains("数据直传胡桃云，本插件不收集劫持任何数据，不会泄露到第三方", StringComparison.Ordinal));

        // 2. 启用：Harmony 补丁 + 后台循环
        plugin.OnEnable();
        MethodBase? target = AccessTools.Method(typeof(PluginSettingPage), "LoadingOverride");
        Check("Harmony resolves PluginSettingPage.LoadingOverride", target is not null);
        Check("Harmony postfix is applied", Harmony.GetPatchInfo(target!)?.Postfixes.Count == 1);

        Type customizer = assembly.GetType("HutaoCloudAutoLogon.SettingsPageCustomizer")!;
        foreach (string name in new[] { "OnPageLoading", "Customize", "Search", "Replace" })
        {
            MethodInfo method = customizer.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
            Check("UI customization method JIT-compiles (WinUI types resolve): " + name, true);
        }

        // 3. 模拟用户在设置页保存了明文密码（宿主此时会把明文写入设置存储）
        Thread.Sleep(1500);
        pluginService.Settings.Store["密码"] = "P@ss-明文-测试";
        pluginService.Settings.Store["账号"] = "";
        Thread.Sleep(3000);
        string? secret = SecretStore(assembly, "TryGet") as string;
        Check("plaintext password moved into Windows Credential Manager", secret == "P@ss-明文-测试");
        bool exists = (bool)SecretStore(assembly, "Exists")!;
        int writeError = (int)(assembly.GetType("HutaoCloudAutoLogon.SecretStore")!.GetProperty("LastWriteError", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!);
        Check("credential store reports the entry exists", exists);
        Check("credential write returned no Win32 error", writeError == 0);
        Check("setting value replaced by placeholder", pluginService.Settings.Store["密码"] is Placeholder);
        Check("no credential-store error reported", !messages.Any(m => m.Contains("凭据管理器", StringComparison.Ordinal)));
        Console.WriteLine("      InfoBar messages: " + (messages.Count == 0 ? "(none)" : string.Join(" / ", messages)));

        // 4. 禁用 / 卸载
        plugin.OnDisable();
        Check("Harmony postfix removed on disable", (Harmony.GetPatchInfo(target!)?.Postfixes.Count ?? 0) == 0);
        plugin.OnUninstall();
        Check("credential deleted on uninstall", SecretStore(assembly, "TryGet") is null);

        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
        return failures == 0 ? 0 : 1;
    }

    private static object? SecretStore(Assembly assembly, string method)
    {
        Type secretStore = assembly.GetType("HutaoCloudAutoLogon.SecretStore")!;
        return secretStore.GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, null);
    }

    private static void Check(string description, bool passed)
    {
        if (!passed)
        {
            failures++;
        }

        Console.WriteLine($"[{(passed ? "PASS" : "FAIL")}] {description}");
    }

    private sealed class FakeServiceProvider(Func<Type, object?> resolve) : IServiceProvider
    {
        public object? GetService(Type serviceType) => resolve(serviceType);
    }

    private sealed class FakePluginService : IPluginService
    {
        public FakeSettingService Settings { get; } = new();

        public event EventHandler? PluginsChanged { add { } remove { } }

        public IPluginSettingService GetSettingService() => Settings;

        public string GetPluginsDirectory() => Path.Combine(Path.GetTempPath(), "harness-plugins");

        public Task<bool> InstallPluginAsync(string path) => throw new NotSupportedException();
        public Task<bool> LoadPluginAsync(string id, bool suppressNotification = false) => throw new NotSupportedException();
        public Task LoadAllPluginsAsync() => throw new NotSupportedException();
        public Task<bool> EnablePluginAsync(string id, bool suppressNotification = false) => throw new NotSupportedException();
        public Task<bool> DisablePluginAsync(string id, bool suppressNotification = false) => throw new NotSupportedException();
        public void UnloadPlugin(string id) => throw new NotSupportedException();
        public void UninstallPlugin(string id) => throw new NotSupportedException();
        public bool TryGetPluginLoadContext(string id, [NotNullWhen(true)] out WeakReference? loadContextReference) => throw new NotSupportedException();
        public PluginInfo? GetPluginInfoById(string id) => null;
        public IReadOnlyList<PluginInfo> GetAllPluginInfos() => [];
        public IReadOnlyList<HutaoPlugin> GetAllPlugins() => [];
        public string? GetPluginPath(string id) => null;
    }

    private sealed class FakeSettingService : IPluginSettingService
    {
        public Dictionary<string, object?> Store { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Descriptions { get; } = new(StringComparer.Ordinal);
        public List<string> Order { get; } = [];

        public Task<T?> GetSettingAsync<T>(string pluginId, string settingName, T? defaultValue = default)
            => Task.FromResult(Store.TryGetValue(settingName, out object? value) ? (T?)value : defaultValue);

        public bool TryGetCachedSetting<T>(string pluginId, string settingName, out T? value)
        {
            if (Store.TryGetValue(settingName, out object? stored) && stored is T typed)
            {
                value = typed;
                return true;
            }

            value = default;
            return false;
        }

        public Task<object?> GetSettingAsync(Type type, string pluginId, string settingName, object? defaultValue = default)
            => Task.FromResult(Store.TryGetValue(settingName, out object? value) ? value : defaultValue);

        public Task SetSettingAsync<T>(string pluginId, string settingName, T? value)
        {
            Store[settingName] = value;
            return Task.CompletedTask;
        }

        public Task SetSettingAsync(Type type, string pluginId, string settingName, object? value)
        {
            Store[settingName] = value;
            return Task.CompletedTask;
        }

        public void RegisterSetting<T>(string pluginId, string settingName, T? defaultValue = default, string? description = null)
        {
            Order.Add(settingName);
            Descriptions[settingName] = description ?? string.Empty;
            Store.TryAdd(settingName, defaultValue);
        }

        public IReadOnlyDictionary<string, List<RegisteredSettingInfo>> GetAllRegisteredSettings() => new Dictionary<string, List<RegisteredSettingInfo>>();
        public IReadOnlyList<RegisteredSettingInfo> GetRegisteredSettings(string pluginId) => [];
        public bool IsSettingRegistered(string pluginId, string settingName) => Store.ContainsKey(settingName);
        public bool IsSupportedType(Type type) => type == typeof(int) || type == typeof(bool) || type == typeof(string);
        public bool IsSupportedType<T>() => IsSupportedType(typeof(T));
    }
}
