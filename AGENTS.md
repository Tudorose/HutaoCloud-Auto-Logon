# AGENTS.md

本文件给在本仓库工作的 AI Agent（Codex / Copilot 等）提供仓库级约定。

## 项目是什么

HutaoCloud-Auto-Logon 是 [Snap.Hutao.Remastered（胡桃工具箱）](https://github.com/SnapHutaoRemasteringProject/Snap.Hutao.Remastered) 的插件：启动后若胡桃云（Hutao Cloud）账号未登录，自动使用插件设置页保存的账号与密码登录。

| 文件 | 作用 |
|---|---|
| `HutaoCloudAutoLogonPlugin.cs` | 插件入口：等待宿主会话恢复、判断登录态、触发登录 |
| `AutoLogonWorker.cs` | 登录流程：失败按 15/45/120 秒重试；密码被拒不重试 |
| `SecretStore.cs` | 密码存取：Windows 凭据管理器（DPAPI，TargetName `HutaoCloudAutoLogon/SnapHutaoCloud.Password`） |
| `SettingsPageCustomizer.cs` | Harmony 注入密码框控件到宿主设置页 |

# 构建与测试

```bash
# 构建插件（需要 .NET SDK，引用本机安装的 Snap.Hutao.Remastered.dll）
dotnet build HutaoCloudAutoLogon.csproj -c Release

# 测试（Node 20+，零依赖）
node --test
```

安装：`powershell -ExecutionPolicy Bypass -File scripts\install.ps1`（先构建 Release，再复制 `bin\Release\HutaoCloudAutoLogon.hutao` 到 `%LOCALAPPDATA%\SnapHutaoRemastered\Plugins\`，文件名必须保持 `HutaoCloudAutoLogon.hutao`）。

## 提交信息

使用 Conventional Commits：`feat:` / `fix:` / `docs:` / `chore:` / `refactor:`。

## Triage（问题分诊）

本仓库启用了自动分诊 Agent，详见 [docs/TRIAGE.md](docs/TRIAGE.md)。**手动分诊（例如 `/triage`）沿用同一套标签体系**：

每个条目恰好 **一个分类 + 一个状态**。

**分类**：`bug`（现有行为不符预期）｜`enhancement`（新功能或改进）

**状态**：

| 标签 | 含义 |
|---|---|
| `needs-triage` | 需要维护者评估或做设计决策 |
| `needs-info` | 等待报告人补充信息 |
| `ready-for-agent` | 需求完整、边界清晰、可独立验证，可交给 AFK Agent |
| `ready-for-human` | 需要人工实现、外部凭据、架构取舍或真机测试 |
| `wontfix` | 不处理 |

**辅助标签**：`question`、`duplicate`、`documentation`、`invalid`。

### 规则

1. 任何发到 issue tracker 的 AI 评论，**必须**以下面这行开头：
   `> *本评论由 AI 在 triage（问题分诊）过程中自动生成。*`
2. `ready-for-agent` / `ready-for-human` 必须附 **Agent Brief**：行为化描述，**不写文件路径与行号**，包含可独立验证的验收标准与明确的 Out of scope。
3. **不关闭 issue**。`wontfix` 只给建议，关闭由维护者执行。
4. 被拒绝的 **enhancement** 写入 `.out-of-scope/<concept>.md`（含决策、理由、历史请求）；**已实现**的功能不要写进去。
5. 分诊前先查 `.out-of-scope/*.md` 与已有 issue，避免重复。
6. 不要编造文件路径、函数名、配置项；不确定就写「需维护者确认」。

### 领域速查

- 「启动后没有自动登录」→ 常见 bug；先确认是否已登录（已登录不会重复登录）
- 「密码错误 / 提示密码被拒」→ 凭据问题，判 `needs-info` 并给核对步骤
- 「禁用插件时保存的密码没生效」→ 已知限制，判 `wontfix` 或 `documentation`
- 「手动退出后插件又把我登进去」→ 已知行为是退出后本次不登录；若相反属 bug
- 「凭据管理器残留」→ 卸载钩子会删除 `HutaoCloudAutoLogon/SnapHutaoCloud.Password`；禁用状态卸载不会，属已知限制
