# MergeFor

**定时自动同步 TFS/GitHub 代码并自动合并 Git 分支** 的 Visual Studio 2022 扩展。

基于 [VisualStudio.Extensibility](https://learn.microsoft.com/zh-cn/visualstudio/extensibility/visualstudio.extensibility/) 新模型开发，进程外隔离运行，插件异常不影响 VS 主进程。

- 开发者：**MoYun**
- 版本：1.6.1
- 适用：Visual Studio 2022 17.14 及以上（amd64 / arm64）

---

## 功能特性

- **定时同步**：按 Profile 配置的间隔自动从远端拉取最新代码，无需手动操作
- **自动合并**：将指定的源分支合并到多个目标分支，支持批量处理
- **多仓库支持**：同时管理 Git 与 TFS 仓库的同步配置
- **冲突策略**：支持「遇冲突停止 / 使用本地 / 使用远程 / 自动合并」四种策略
- **自动提交与推送**：合并后可自动生成提交并推送回远端
- **图形化配置**：内置「同步配置」工具窗口，可视化编辑配置，支持回显修改保存
- **状态可视化**：「同步状态」窗口展示每个 Profile 的最近执行结果、分支统计、耗时与失败原因，并在同步完成后自动刷新
- **连接自检**：设置窗口提供「测试连接」，只读校验仓库地址与凭据，不会合并或推送
- **安全存储**：Token 通过 DPAPI（CurrentUser 范围）加密存储，配置文件不留明文
- **自动初始化**：扩展首次加载时自动创建默认配置文件（含禁用的示例 Profile）

---

## 安装

1. 从 Releases 下载 `MergeFor.vsix`
2. 双击安装（或通过 VS → 扩展 → 管理扩展 安装本地 vsix）
3. 重启 Visual Studio
4. 安装后首次触发任一 MergeFor 命令时，配置文件将自动生成

---

## 快速开始

1. 菜单栏 → **扩展** → **MergeFor → 同步设置** 打开配置窗口
2. 修改示例配置或点击「添加配置」新增 Profile
3. 填写仓库地址、本地路径、源分支、目标分支（逗号分隔）、Token 等字段
4. 勾选「启用」并点击「保存」，定时任务立即生效
5. 通过 **扩展 → MergeFor → 立即同步合并** 可手动触发一次
6. 通过 **扩展 → MergeFor → 同步状态** 查看执行结果与日志

---

## 配置说明

配置文件位于：`%APPDATA%\MergeFor\config.json`

首次运行时自动生成，含一个禁用的示例 Profile。建议通过图形界面编辑；如需手动修改，请确保 VS 已关闭或扩展未在执行同步。

### 配置文件结构

```json
{
  "Profiles": [
    {
      "Id": "<GUID>",
      "Name": "配置名称",
      "Enabled": true,
      "Type": "Git | Tfs",
      "RepositoryUrl": "仓库地址",
      "LocalPath": "本地克隆路径（Git 必填）",
      "Token": "<DPAPI 加密后的 Base64 字符串>",
      "UserName": "用户名（可选）",
      "SourceBranch": "源分支",
      "TargetBranches": ["目标分支1", "目标分支2"],
      "ConflictStrategy": "StopOnConflict | UseOurs | UseTheirs | AutoMerge",
      "IntervalMinutes": 60,
      "AutoCommit": true,
      "AutoPush": true,
      "CommitMessageTemplate": "Auto-merge {SourceBranch} into {TargetBranch} at {Timestamp}"
    }
  ]
}
```

### 字段说明

| 字段 | 类型 | 必填 | 说明 |
|------|------|------|------|
| `Id` | string | 自动 | Profile 唯一标识，新增时自动生成 GUID |
| `Name` | string | 是 | 配置名称，用于界面展示 |
| `Enabled` | bool | 是 | 是否启用定时同步；`false` 时不参与调度 |
| `Type` | enum | 是 | 仓库类型：`Git` 或 `Tfs` |
| `RepositoryUrl` | string | 是 | 仓库地址。Git 填仓库 URL；TFS 填形如 `https://dev.azure.com/{组织}/{项目}/_git/{仓库}` 的地址（常见变体见下） |
| `LocalPath` | string | Git 必填 | 本地工作目录；不存在时自动克隆，存在则增量拉取 |
| `Token` | string | TFS 必填 | Personal Access Token，存储时经 DPAPI 加密。换机器/换账户后需重新填写 |
| `UserName` | string | 否 | 用户名（部分 Git 认证场景使用） |
| `SourceBranch` | string | 是 | 合并的源分支，例如 `main`、`develop` |
| `TargetBranches` | string[] | 是 | 待合并的目标分支列表，支持多个 |
| `ConflictStrategy` | enum | 是 | 冲突处理策略，见下表 |
| `IntervalMinutes` | int | 是 | 定时间隔（分钟），最小 1，默认 60；非法值自动回退 60 |
| `AutoCommit` | bool | 否 | 合并成功后是否自动提交，默认 `true` |
| `AutoPush` | bool | 否 | 提交后是否自动推送到远端，默认 `true` |
| `CommitMessageTemplate` | string | 否 | 提交信息模板，支持 `{SourceBranch}` `{TargetBranch}` `{Timestamp}` 占位符 |

### 冲突策略

| 策略值 | 含义 |
|--------|------|
| `StopOnConflict` | 遇冲突立即中止合并并清理工作区，该 Profile 标记为失败 |
| `UseOurs` | 冲突时保留本地版本（`git merge -X ours`） |
| `UseTheirs` | 冲突时保留远端版本（`git merge -X theirs`） |
| `AutoMerge` | 由 Git 尝试自动合并（非冲突文件自动合并，冲突文件保留标记） |

### 提交信息占位符

| 占位符 | 替换值 |
|--------|--------|
| `{SourceBranch}` | 当前 Profile 的源分支名 |
| `{TargetBranch}` | 当前正在处理的目标分支名 |
| `{Timestamp}` | 提交时刻，格式 `yyyy-MM-dd HH:mm:ss` |

### TFS / Azure DevOps 仓库地址

`Type` 为 `Tfs` 时，`RepositoryUrl` 需指向具体仓库。支持以下形式：

| 形式 | 示例 |
|------|------|
| Azure DevOps | `https://dev.azure.com/{组织}/{项目}/_git/{仓库}` |
| 旧版 | `https://{组织}.visualstudio.com/{项目}/_git/{仓库}` |
| 旧版带集合 | `https://{组织}.visualstudio.com/DefaultCollection/{项目}/_git/{仓库}` |
| 本地 TFS | `https://{服务器}/tfs/DefaultCollection/{项目}/_git/{仓库}` |
| SSH | `git@ssh.dev.azure.com:v3/{组织}/{项目}/{仓库}` |

以下情况会自动处理：从浏览器地址栏复制带来的 `?path=...` 查询串、结尾斜杠、`.git` 后缀、名称中的空格（`%20`）。SSH 地址会被转换为等价的 HTTPS 地址并使用 PAT 认证。

建议填写后在设置窗口点「测试连接」验证；地址缺少 `_git` 段或项目名时会给出明确提示。

> 目标分支必须是远端已存在的分支。若分支名拼写错误，该分支会被跳过并提示，不会在远端新建分支。

---

## 架构概览

```
MergeForExtension              扩展入口，注册 DI 服务
├── Commands/
│   ├── OpenSettingsCommand    打开配置窗口
│   ├── OpenSyncStatusCommand  打开状态窗口
│   └── SyncNowCommand         手动触发同步
├── ToolWindows/
│   ├── SettingsToolWindow     配置窗口（RemoteUI）
│   └── SyncStatusToolWindow   状态窗口（RemoteUI）
├── Services/
│   ├── SyncConfigurationService  配置加载/保存/加密（线程安全）
│   ├── SyncScheduler             定时调度（Timer + 信号量重入保护，幂等启动）
│   ├── SyncOrchestrator          同步编排（克隆/拉取/合并/提交/推送）
│   ├── SyncResultStore           保存各配置的最近执行结果（供状态窗口展示）
│   ├── GitService                Git 命令封装（参数化防注入、凭据走环境变量、超时保护）
│   ├── TfsService                TFS / Azure DevOps 仓库同步
│   ├── TfsRepositoryLocation     TFS 仓库地址解析（组织/项目/仓库）
│   ├── SyncLogService            按天滚动的文件日志
│   ├── WorkingDirectoryLock      按工作目录串行化，避免并发操作同一仓库
│   └── ThemeDetector             VS 主题检测（兼容 17.x / 18.x）
└── Models/
    ├── SyncProfile               配置模型
    └── SyncResult                执行结果与分支统计
```

### 关键设计

- **线程安全**：配置读写全程加锁，枚举使用快照；定时回调通过 `SemaphoreSlim` 防止同一 Profile 重入；另按工作目录加锁，避免多个 Profile 并发操作同一仓库
- **安全防护**：Git 命令使用 `ArgumentList` 逐参数追加防注入；Token 经 `GIT_CONFIG_COUNT` 环境变量注入为 `http.extraheader`，不出现在命令行参数、URL、`.git/config` 或日志中；DPAPI 加密存储
- **失败即停**：`fetch` / `pull` / 提交 / 推送失败都会中止对应分支并计入失败，不会用陈旧代码继续合并
- **超时保护**：单条 git 命令有超时上限，并禁用交互式凭据提示，避免网络异常时任务永久挂起
- **状态准确**：单次同步支持 `Succeeded / PartialSuccess / Failed` 三态，按分支统计推断最终结果
- **一次性初始化**：`SyncConfigurationService.EnsureInitializedAsync` 使用 `SemaphoreSlim + volatile` 实现，无外部依赖，初始化失败不阻塞组件加载
- **分支安全**：目标分支必须已存在于远端，才会创建本地跟踪分支；分支名拼写错误会跳过并提示，不会凭空创建分支

---

## 开发与构建

```bash
dotnet build MergeFor.csproj
```

输出：`bin\Debug\net8.0-windows8.0\MergeFor.vsix`

调试：在 VS 中将 MergeFor 设为启动项目，按 F5 部署到实验实例。

### 依赖

- .NET 8.0
- Microsoft.VisualStudio.Extensibility.Sdk 17.14
- System.Security.Cryptography.ProtectedData 9.0（DPAPI 加密）

---

## 许可

详见 LICENSE。

---

## 版本历史

### 1.6.1

- 修复目标分支显示为 `RemoteUI.Internals.ObjectProxy`：自定义选项类型无法被 RemoteUI 代理，改用纯字符串集合
- 源分支与目标分支统一改为下拉单选，不再手工输入

### 1.6.0

- **分支改为下拉选择**：源分支从下拉列表选择，目标分支用复选框多选，不再手填容易拼错的分支名
- 分支列表取自仓库真实数据：优先远端实时查询（`git ls-remote`），远端不可达时回退到本地克隆的缓存
- 切换配置或改完仓库地址后自动加载分支列表，也可点「刷新」手动重取
- 当填写的分支不在候选列表中时给出提示（仍允许保存，用于远端刚建分支等场景）

### 1.5.1

- 状态窗口底部改为显示日志的真实绝对路径，不再显示 `%APPDATA%` 占位符

### 1.5.0

- **同步状态窗口改为展示执行历史**：每次执行保留一条记录，不再被下一次覆盖
- 支持回溯任意一次同步的状态、分支统计、耗时与失败原因，按执行时间倒序排列
- 历史持久化到 `%APPDATA%\MergeFor\history.json`，重启 VS 后仍可查看
- 保留最近 500 条，超出后自动丢弃最旧的，避免文件无限增长
- 配置被删除后，其历史记录仍会展示（名称取自记录快照）

### 1.4.1

- 登录成功后自动清除配置中已失效的凭据，无需再手动清空 Token
- 修复：配置里的旧 Token 通过 `http.extraheader` 覆盖系统凭据管理器，
  导致重新登录后同步依然失败的问题

### 1.4.0

- 新增「登录仓库凭据」命令：凭据过期时可主动调起系统登录窗口（Git Credential Manager），无需手填 Token
- 自动识别仓库类型：GitHub 走 GCM 的 GitHub 登录流程，Azure DevOps / TFS 走 OAuth 浏览器登录
- 登录凭据由系统凭据管理器保存，本工具不接触、不存储凭据
- 未安装或无法运行 GCM 时给出明确指引，而不是静默失败

### 1.3.1

- 同步失败时显示具体原因（Token 失效 / 仓库不存在 / 网络不通 / 超时），不再只有笼统的"拉取失败"
- 补充开发约定文档，明确每次改动必须递增版本号

### 1.3.0

本版本集中修复了会直接影响正确性与数据安全的问题。

- **定时同步真正生效**：此前定时器只有「保存配置」一个启动入口，重启 VS 后自动同步不会运行。现在扩展加载即启动，并由各组件初始化兜底（幂等，重复调用不会重置计时）
- **不再吞掉用户未提交的改动**：自动提交改为只提交合并结果，此前 `git add -A` 会把工作区里未提交的半成品一并卷入并推送
- **目标分支不会被凭空创建**：分支名写错时改为跳过并提示，此前会从当前 HEAD 新建分支并推送到远端
- **Token 不再泄露**：认证凭据从命令行参数改为经环境变量注入，命令行、日志、`.git/config` 均不再包含 Token
- **Token 换机不再损坏**：无法解密的 Token 会原样保留并提示重新填写，此前会被当作明文二次加密导致永久丢失
- **TFS 地址解析修正**：按 `{组织}/{项目}/_git/{仓库}` 正确解析，此前缺项目段导致 TFS 模式不可用；同时支持 SSH 地址与带查询串的浏览器链接
- **同步状态窗口可用**：新增「同步状态」菜单项，展示执行结果、分支统计、耗时与失败原因，同步完成后自动刷新
- **测试连接**：设置窗口新增只读的连接自检
- **健壮性**：fetch/pull/提交失败即中止；git 命令带超时并禁用交互提示；同一工作目录的多个配置串行执行；合并源改用远端最新提交
- **主题检测修正**：改为读取 VS 统一设置，兼容 VS 17.x / 18.x，修复深色主题下文字不可见

### 1.2.0

- 新增执行日志功能：每次同步（成功/失败）都写入日志文件
- 日志位置：`%APPDATA%\MergeFor\logs\sync-YYYY-MM-DD.log`（按天滚动）
- 失败时记录异常类型、消息和完整堆栈跟踪，便于排查
- 日志服务线程安全（SemaphoreSlim 串行化写入），多 Profile 并发不会交错

### 1.1.5

- 修复 Token 输入框无法输入的问题（移除掩码逻辑，改为直接双向绑定）
- Token 保存时仍经 DPAPI 加密存储，安全性不变

### 1.1.4

- 修复设置窗口打开时 XAML 解析异常（`SystemColors.ControlDarkBrushBrushKey` 拼写错误）

### 1.1.3

- 版本号占位升级

### 1.1.2

- 修复添加/删除/保存按钮点击无响应问题（ViewModel 标注 `DataContract`/`DataMember`，命令改用 `AsyncCommand`）
- 左侧边栏正确展示配置文件中的 Profile 列表，支持回显修改保存
- 同步状态窗口适配深色主题
- 扩展描述改为字面量，避免资源引用解析失败

### 1.1.1

- 修复设置窗口 Tab 标题显示为资源键的问题
- 修复深色主题下文字不可见的问题
- 修复错误消息前景色在深色主题下不可见的问题

### 1.1.0

- 初始版本：定时同步、自动合并、图形化配置、状态可视化
