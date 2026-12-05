// Copyright (c) 2026 AzhC
// Licensed under the MIT license.

using CommunityToolkit.Mvvm.Messaging;
using Snap.Hutao.Remastered.API.Model;
using Snap.Hutao.Remastered.API.Setting;
using Snap.Hutao.Remastered.Service.Hutao;
using Snap.Hutao.Remastered.Service.Notification;
using Snap.Hutao.Remastered.Service.Plugin;
using PassportResponse = Snap.Hutao.Remastered.Web.Response.Response;

namespace HutaoCloudAutoLogon;

/// <summary>
/// 胡桃云自动登录的全部逻辑。本文件不包含任何网络代码：账号与密码只在进程内交给宿主自己的
/// <see cref="HutaoUserOptions.LoginAsync"/>，与“用户登录”页里的登录按钮走的是同一个方法。
/// </summary>
internal sealed class AutoLogonWorker
{
    public const string AccountSettingName = "账号";
    public const string PasswordSettingName = "密码";

    /// <summary>设置页里表示“密码已受保护保存”的占位符。</summary>
    public const string PasswordPlaceholder = "••••••••";

    /// <summary>显示在密码输入框正下方的备注。</summary>
    public const string PrivacyNotice = "数据直传胡桃云，本插件不收集劫持任何数据，不会泄露到第三方";

    /// <summary>密码受保护方式的说明。</summary>
    public const string PasswordUsageHint =
        "保存后密码自动转入 Windows 凭据管理器加密保管，此处仅显示 ••••••••；勾选“显示密码”可查看已保存的密码；要修改请直接输入新密码并保存；留空保存或点击“重置”即删除已保存的密码。";

    private const string Title = "胡桃云自动登录";

    private const string AccountDescription =
        "胡桃云账号：注册胡桃通行证（Snap Hutao Passport）时使用的邮箱或用户名";

    private const string PasswordDescription = PrivacyNotice + "\r\n" + PasswordUsageHint;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan HostInitializationTimeout = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan StartupGracePeriod = TimeSpan.FromSeconds(3);

    // 仅当宿主报告“网络请求异常”时才按此间隔重试；密码被拒绝不会重试。
    private static readonly TimeSpan[] TransportRetryDelays =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(45),
        TimeSpan.FromSeconds(120),
    ];

    private readonly IPluginService pluginService;
    private readonly IPluginSettingService settingService;
    private readonly IMessenger messenger;
    private readonly HutaoUserOptions userOptions;
    private readonly string pluginId;
    private readonly object gate = new();

    private PluginSetting<string> accountSetting = null!;
    private PluginSetting<string> passwordSetting = null!;

    private CancellationTokenSource? cancellation;
    private Task? loop;
    private bool storeFailureReported;
    private string? lastReportedError;

    // 守护密码的状态缓存：设置值未变化时不访问凭据管理器（见 ProtectPasswordAsync）。
    private string? lastRawPassword;
    private SecretChange lastSecretChange;

    public AutoLogonWorker(IServiceProvider serviceProvider, IPluginService pluginService, string pluginId)
    {
        this.pluginService = pluginService;
        this.pluginId = pluginId;
        settingService = pluginService.GetSettingService();
        messenger = serviceProvider.GetService(typeof(IMessenger)) as IMessenger
            ?? throw new InvalidOperationException("IMessenger is not available from the host service provider.");
        userOptions = serviceProvider.GetService(typeof(HutaoUserOptions)) as HutaoUserOptions
            ?? throw new InvalidOperationException("HutaoUserOptions is not available from the host service provider.");
    }

    /// <summary>在宿主的插件设置页注册“账号”和“密码”两个设置项，注册顺序即页面上的显示顺序。</summary>
    public void RegisterSettings()
    {
        accountSetting = new PluginSetting<string>(pluginService, AccountSettingName, string.Empty);
        passwordSetting = new PluginSetting<string>(pluginService, PasswordSettingName, string.Empty);

        accountSetting.Register(pluginId, AccountDescription);
        passwordSetting.Register(pluginId, PasswordDescription);
    }

    /// <summary>启动后台循环。可重复调用：宿主在已加载的插件上再次启用时只触发 OnEnable，不会再次 OnLoad。</summary>
    public void Start()
    {
        CancellationToken token;

        lock (gate)
        {
            if (loop is { IsCompleted: false })
            {
                return;
            }

            cancellation = new CancellationTokenSource();
            token = cancellation.Token;
            loop = Task.Run(() => RunAsync(token));
        }
    }

    /// <summary>停止后台循环并等待它退出，之后不再持有任何插件类型，宿主即可回收插件程序集。</summary>
    public void Stop()
    {
        CancellationTokenSource? source;
        Task? task;

        lock (gate)
        {
            source = cancellation;
            task = loop;
            cancellation = null;
            loop = null;
        }

        if (source is null)
        {
            return;
        }

        source.Cancel();

        if (task is not null)
        {
            try
            {
                task.Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // 取消期间的异常无需上报。
            }
        }

        source.Dispose();
    }

    private async Task RunAsync(CancellationToken token)
    {
        using PeriodicTimer timer = new(PollInterval);

        bool firstTick = true;
        bool retryPending = false;
        int retryIndex = 0;
        DateTimeOffset retryAt = default;

        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                // 1. 守护密码：把设置页里新保存的明文密码转入凭据管理器。
                SecretChange change = await ProtectPasswordAsync(token).ConfigureAwait(false);

                string account = accountSetting.Value?.Trim() ?? string.Empty;
                bool credentialsReady = account.Length > 0 && change is not SecretChange.None;

                // 2. 新保存的凭据或账号被清空，都会取消尚未执行的重试。
                if (change == SecretChange.Stored || !credentialsReady)
                {
                    retryPending = false;
                    retryIndex = 0;
                }

                bool due = firstTick
                    || change == SecretChange.Stored
                    || (retryPending && DateTimeOffset.UtcNow >= retryAt);

                bool firstAttempt = firstTick;
                firstTick = false;
                if (!credentialsReady || !due)
                {
                    continue;
                }

                // 3. 尝试登录。
                if (firstAttempt)
                {
                    // 启动时的保险：给并行执行的宿主会话恢复留出先完成的时间。
                    await Task.Delay(StartupGracePeriod, token).ConfigureAwait(false);
                }

                AttemptOutcome outcome = await AttemptAsync(account, token).ConfigureAwait(false);

                switch (outcome)
                {
                    case AttemptOutcome.LoggedIn:
                        messenger.Send(InfoBarMessage.Success(Title, $"已自动登录：{account}"));
                        break;

                    case AttemptOutcome.TransportFailed when retryIndex < TransportRetryDelays.Length:
                        TimeSpan delay = TransportRetryDelays[retryIndex];
                        retryIndex++;
                        retryAt = DateTimeOffset.UtcNow + delay;
                        retryPending = true;
                        messenger.Send(InfoBarMessage.Warning(Title, $"网络请求失败，{(int)delay.TotalSeconds} 秒后自动重试（第 {retryIndex}/{TransportRetryDelays.Length} 次）"));
                        break;

                    case AttemptOutcome.TransportFailed:
                        retryPending = false;
                        messenger.Send(InfoBarMessage.Warning(Title, "网络请求失败，已停止自动重试。网络恢复后，重新启用插件或在设置中重新保存一次账号即可再次尝试。"));
                        break;

                    case AttemptOutcome.Rejected:
                        messenger.Send(InfoBarMessage.Error(Title, "登录被胡桃云拒绝，请检查插件设置中保存的账号与密码。修改并保存后会立即重试。"));
                        break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 后台循环不能悄悄退出：同一种错误只上报一次，然后继续轮询。
                if (!string.Equals(lastReportedError, ex.ToString(), StringComparison.Ordinal))
                {
                    lastReportedError = ex.ToString();
                    messenger.Send(InfoBarMessage.Error(Title, ex));
                }
            }
        }
    }

    /// <summary>
    /// 宿主的设置页把字符串设置原样存成 JSON 文件。这里在用户保存后的一秒内把明文密码转入
    /// Windows 凭据管理器，再把设置里的值替换成占位符，覆盖磁盘上的明文。
    /// </summary>
    private async Task<SecretChange> ProtectPasswordAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        string raw = await settingService.GetSettingAsync<string>(pluginId, PasswordSettingName, string.Empty).ConfigureAwait(false) ?? string.Empty;

        // 设置值未变化时短路返回：设置读取命中宿主内存缓存，凭据管理器只在值发生转移时访问，
        // 后台循环因此不再每秒轮询 CredRead/CredFree。
        if (string.Equals(raw, lastRawPassword, StringComparison.Ordinal))
        {
            return lastSecretChange;
        }

        if (raw.Length == 0)
        {
            // 用户清空了密码框（或点击了“重置”）：一并删除已保存的密码。
            lastRawPassword = raw;
            lastSecretChange = SecretChange.None;
            SecretStore.TryDelete();
        }
        else if (string.Equals(raw, PasswordPlaceholder, StringComparison.Ordinal))
        {
            lastRawPassword = raw;
            lastSecretChange = SecretStore.Exists() ? SecretChange.Unchanged : SecretChange.None;
        }
        else
        {
            // 设置里出现了新的明文密码。写入失败时不更新 lastRawPassword，下一秒自动重试。
            if (!SecretStore.TrySet(raw))
            {
                if (!storeFailureReported)
                {
                    storeFailureReported = true;
                    messenger.Send(InfoBarMessage.Error(Title, $"无法写入 Windows 凭据管理器（错误码 0x{SecretStore.LastWriteError:X8}），密码尚未保存，正在自动重试。"));
                }

                return SecretChange.None;
            }

            storeFailureReported = false;
            passwordSetting.Value = PasswordPlaceholder;

            // 记住的是本次处理的明文；占位符写回是 fire-and-forget，缓存追赶后只产生一次转移。
            lastRawPassword = raw;
            lastSecretChange = SecretChange.Unchanged;
            return SecretChange.Stored;
        }

        return lastSecretChange;
    }

    private async Task<AttemptOutcome> AttemptAsync(string account, CancellationToken token)
    {
        // 宿主在“后台初始化”阶段并行执行 会话恢复 与 插件加载，先等它自己的登录态恢复结束。
        try
        {
            await userOptions.WaitUserInfoInitializationAsync().WaitAsync(HostInitializationTimeout, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // 初始化卡住也不能永远阻塞自动登录，继续按当前状态判断。
        }

        if (userOptions.IsLoggedIn)
        {
            return AttemptOutcome.AlreadyLoggedIn;
        }

        string? password = SecretStore.TryGet();
        if (string.IsNullOrEmpty(password))
        {
            return AttemptOutcome.Skipped;
        }

        bool requestFailed = false;
        using (InfoBarCapture capture = new(messenger))
        {
            try
            {
                // 与登录对话框完全相同的调用。密码在进程内交给胡桃官方的 HutaoPassportClient，
                // 由它用内置 RSA 公钥加密后发往胡桃云；本插件不发起任何网络请求。
                await userOptions.LoginAsync(account, password, resuming: true, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 宿主的请求管线会把网络异常转成失败响应而不抛出；能走到这里的只有超时/取消等传输层问题。
                requestFailed = true;
            }
            finally
            {
                password = null;
            }

            if (userOptions.IsLoggedIn)
            {
                return AttemptOutcome.LoggedIn;
            }

            return requestFailed || capture.IsTransportFailure ? AttemptOutcome.TransportFailed : AttemptOutcome.Rejected;
        }
    }

    /// <summary>
    /// 登录期间宿主会通过 IMessenger 弹出错误 InfoBar。临时订阅即可拿到失败原因，
    /// 并据“网络请求异常”的返回码区分“断网”与“密码被拒”。
    /// </summary>
    private sealed class InfoBarCapture : IDisposable
    {
        private readonly IMessenger messenger;
        private readonly object recipient = new();
        private readonly List<string> messages = [];

        public InfoBarCapture(IMessenger messenger)
        {
            this.messenger = messenger;
            messenger.Register<InfoBarMessage>(recipient, OnMessage);
        }

        public bool IsTransportFailure
        {
            get
            {
                // 宿主对请求异常统一返回 Response.publicFailure，并按“状态：{0} | 信息：{1}”显示。
                string decimalCode = PassportResponse.publicFailure.ToString();
                string hexCode = PassportResponse.publicFailure.ToString("X");
                lock (messages)
                {
                    return messages.Any(message =>
                        message.Contains(decimalCode, StringComparison.Ordinal) ||
                        message.Contains(hexCode, StringComparison.Ordinal));
                }
            }
        }

        public void Dispose()
        {
            messenger.UnregisterAll(recipient);
        }

        private void OnMessage(object recipient, InfoBarMessage message)
        {
            lock (messages)
            {
                messages.Add($"{message.Title}\n{message.Message}");
            }
        }
    }

    private enum SecretChange
    {
        /// <summary>没有可用的密码。</summary>
        None,

        /// <summary>密码已受保护保存，且没有变化。</summary>
        Unchanged,

        /// <summary>用户刚刚保存了新密码。</summary>
        Stored,
    }

    private enum AttemptOutcome
    {
        Skipped,
        AlreadyLoggedIn,
        LoggedIn,
        TransportFailed,
        Rejected,
    }
}
