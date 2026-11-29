# 胡桃云自动登录 · HutaoCloudAutoLogon

[胡桃工具箱 Snap.Hutao.Remastered](https://github.com/SnapHutaoRemasteringProject/Snap.Hutao.Remastered) 的插件：**胡桃工具箱启动后，若胡桃云账号处于未登录状态，自动使用插件设置页中保存的账号与密码完成登录。**

## 功能

- 启动后自动登录胡桃云（可在设置里关闭）。已登录时不会重复登录，也不会切换当前账号。
- 账号与密码都在胡桃自带的「插件设置」页里保存：密码默认以掩码显示，勾选 **「显示密码」** 可查看；密码输入框正下方有备注：**数据直传胡桃云，本插件不收集劫持任何数据，不会泄露到第三方**。
- 密码保存在 **Windows 凭据管理器**（由 Windows 用 DPAPI 按当前用户加密），宿主的设置文件里不保留明文。
- 登录结果用胡桃自带的 InfoBar 通知。网络请求失败会按 15 秒 / 45 秒 / 120 秒自动重试；密码被拒绝不会反复重试。

## 隐私与安全

- 本插件**没有任何网络、遥测或日志代码**。登录时，账号与密码在进程内直接交给胡桃自己的 `HutaoUserOptions.LoginAsync`，由胡桃官方客户端 `HutaoPassportClient` 用内置 RSA 公钥加密后发往胡桃云（`…/Passport/v2/Login`），与手动点击「登录」是同一条路径。
- 密码明文只会在两处短暂出现：你输入的时候，以及点击「保存」后的大约 1 秒内（宿主先把字符串设置写入 JSON，插件随即把它转入凭据管理器，并把设置文件覆盖为占位符 `••••••••`）。
- 插件被**禁用**期间保存的密码不会被转移；请在启用状态下保存密码。
- 卸载插件时会删除凭据管理器中的密码。若在插件禁用状态下卸载，宿主不会调用插件的卸载钩子，可到「控制面板 → 凭据管理器 → Windows 凭据」手动删除 `HutaoCloudAutoLogon/SnapHutaoCloud.Password`。

## 安装

1. 需要已安装胡桃工具箱 Snap.Hutao.Remastered（自包含 .NET 11 版本）。本插件按产品版本 `1.0.0+b0fa7ce2` 的源码核对。
2. 安装：`powershell -ExecutionPolicy Bypass -File scripts\install.ps1`（会先构建 Release），或手动把 `bin\Release\HutaoCloudAutoLogon.hutao` 复制到 `%LOCALAPPDATA%\SnapHutaoRemastered\Plugins\`。
   文件名必须保持 `HutaoCloudAutoLogon.hutao`：宿主用文件名作为插件 ID，并按 `{ID}.dll` 查找入口程序集。
3. 重启胡桃工具箱，在「插件管理」里确认插件已启用，进入「胡桃云自动登录 → 设置」，填写账号和密码，分别点击「保存」。

## 使用

- 保存密码后，如果当前未登录，会立即自动登录；之后每次启动都会在胡桃完成会话恢复后检查并自动登录。
- 修改密码：在密码框输入新密码并保存。删除密码：清空密码框后保存，或点击「重置」。
- 手动退出登录后，插件不会在本次运行中重新登录；下次启动、重新启用插件或重新保存账号时才会。

## 设置项

| 设置 | 控件 | 说明 |
|---|---|---|
| 账号 | 文本框 | 胡桃通行证（Snap Hutao Passport）的邮箱或用户名，明文保存在设置文件中 |
| 密码 | 密码框 + 显示密码 | 受保护保存，见上文 |
| 自动登录 | 开关 | 默认开启 |

## 工作原理与涉及的宿主接口

| 宿主类型 | 用途 |
|---|---|
| `Snap.Hutao.Remastered.Service.Hutao.HutaoUserOptions`（DI 单例） | `WaitUserInfoInitializationAsync()` 等待启动时的会话恢复；`IsLoggedIn` 判断登录态；`LoginAsync(username, password, resuming, token)` 与登录按钮是同一个方法，负责令牌持久化（`LocalSetting` 的 `PassportUserName` / `PassportRefreshToken`）和用户信息刷新 |
| `Snap.Hutao.Remastered.Web.Hutao.HutaoPassportClient` | 胡桃官方登录客户端，RSA 加密后 POST `{Root}/Passport/v2/Login`（由上面的方法间接调用，插件不直接调用） |
| `Snap.Hutao.Remastered.Service.Notification.InfoBarMessage` + `IMessenger` | 发送登录结果通知；登录期间临时订阅以区分“网络异常”与“密码被拒” |
| `Snap.Hutao.Remastered.Service.Plugin.IPluginSettingService` | 读写插件设置 |

### 设置页定制

宿主设置页对所有字符串设置一律使用明文 `TextBox`，没有密码控件。为了得到「密码框 + 显示密码复选框 + 框下备注」，插件用 Harmony（宿主自带 `0Harmony.dll`，官方 SDK 的 TestPlugin 也是这样向宿主界面注入内容的）在 `PluginSettingPage.LoadingOverride` 之后，把本插件「密码」项的文本框替换为 `PasswordBox` + `CheckBox`，并在下方插入备注。所有逻辑都在 try/catch 里：一旦失败就退回宿主原本的文本框，密码仍由后台任务转入凭据管理器，自动登录不受影响。

## 构建

```powershell
dotnet build -c Release
# 胡桃不在默认目录时：
dotnet build -c Release -p:HutaoInstallDir="D:\Apps\Snap.Hutao.Remastered"
```

产物：`bin\Release\HutaoCloudAutoLogon.hutao`（由 NuGet 包 `Snap.Hutao.Plugin.SDK` 自带的 targets 在 Build 后自动打包）。插件没有除该 SDK 之外的任何 NuGet 依赖，宿主程序集只在编译期引用。

## 目录结构

```
HutaoCloudAutoLogon.csproj        net11.0 类库；引用宿主目录中的 Snap.Hutao.Remastered.dll / CommunityToolkit.Mvvm.dll / Microsoft.WinUI.dll / 0Harmony.dll
HutaoCloudAutoLogonPlugin.cs      [PluginMain] 入口，五个生命周期方法
AutoLogonWorker.cs                后台循环：守护密码、触发登录、重试与通知
SecretStore.cs                    Windows 凭据管理器 P/Invoke
SettingsPageCustomizer.cs         设置页密码框定制（Harmony）
manifest.json / icon.png          插件元数据与图标
scripts/install.ps1               构建并安装到胡桃插件目录
```

## 已知限制

- 设置页在插件启用之前就已打开时，需要重新进入设置页才能看到密码框。
- 宿主更新若改变设置页结构，密码框定制会自动失效（退回普通文本框），自动登录功能不受影响。
- 宿主的设置页把密码保存为字符串设置，所以「保存」后的约 1 秒内设置文件中会短暂存在明文，这是宿主设计决定的，无法由插件完全避免。

## 开发自检（不启动胡桃）

`tools\PluginHarness` 在宿主进程之外复现宿主的加载流程：解包 `.hutao` → 用宿主自己的 `PluginAssemblyLoadContext` 加载 → 查找 `[PluginMain]` 类型 → 无参构造 → `OnLoad` / `OnEnable` / `OnDisable`，并检查 Harmony 补丁的打上与卸除、密码从设置转入凭据管理器、卸载时删除凭据。它只验证“能否加载、逻辑是否按预期运转”，不渲染界面，也不触发真实登录。

```powershell
dotnet run --project tools\PluginHarness -c Release -- bin\Release\HutaoCloudAutoLogon.hutao "$env\TEMP\hutao-harness"
```

最后一次运行：全部检查通过。
