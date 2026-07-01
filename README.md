# MergeFor

**定时自动同步 TFS/GitHub 代码并自动合并 Git 分支** 的 Visual Studio 2022 扩展。

基于 [VisualStudio.Extensibility](https://learn.microsoft.com/zh-cn/visualstudio/extensibility/visualstudio.extensibility/) 新模型开发，进程外隔离运行，插件异常不影响 VS 主进程。

- 开发者：**MoYun**
- 版本：1.1.0
- 适用：Visual Studio 2022 17.14 及以上（amd64 / arm64）

---

## 功能特性

- **定时同步**：按 Profile 配置的间隔自动从远端拉取最新代码，无需手动操作
- **自动合并**：将指定的源分支合并到多个目标分支，支持批量处理
- **多仓库支持**：同时管理 Git 与 TFS 仓库的同步配置
- **冲突策略**：支持「遇冲突停止 / 使用本地 / 使用远程 / 自动合并」四种策略
- **自动提交与推送**：合并后可自动生成提交并推送回远端
- **图形化配置**：内置「同步配置」工具窗口，可视化编辑配置，支持回显修改保存
- **状态可视化**：「同步状态」窗口实时展示每个 Profile 的执行结果与分支统计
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
| `RepositoryUrl` | string | 是 | 仓库地址（Git 为 `.git` URL，TFS 为仓库页面 URL） |
| `LocalPath` | string | Git 必填 | 本地工作目录；不存在时自动克隆，存在则增量拉取 |
| `Token` | string | TFS 必填 | Personal Access Token，存储时经 DPAPI 加密 |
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

---

## 架构概览

```
MergeForExtension              扩展入口，注册 DI 服务
├── Commands/
│   ├── OpenSettingsCommand    打开配置窗口
│   └── SyncNowCommand         手动触发同步
├── ToolWindows/
│   ├── SettingsToolWindow     配置窗口（RemoteUI）
│   └── SyncStatusToolWindow   状态窗口（RemoteUI）
├── Services/
│   ├── SyncConfigurationService  配置加载/保存/加密（线程安全）
│   ├── SyncScheduler             定时调度（Timer + 信号量重入保护）
│   ├── SyncOrchestrator          同步编排（克隆/拉取/合并/提交/推送）
│   ├── GitService                Git 命令封装（参数化防注入）
│   └── TfsService                TFS REST API 同步
└── Models/
    ├── SyncProfile               配置模型
    └── SyncResult                执行结果与分支统计
```

### 关键设计

- **线程安全**：配置读写全程加锁，枚举使用快照；定时回调通过 `SemaphoreSlim` 防止同一 Profile 重入
- **安全防护**：Git 命令使用 `ArgumentList` 逐参数追加防注入；Token 通过 `http.extraheader` 传递避免泄露到 URL；DPAPI 加密存储
- **状态准确**：单次同步支持 `Succeeded / PartialSuccess / Failed` 三态，按分支统计推断最终结果
- **一次性初始化**：`SyncConfigurationService.EnsureInitializedAsync` 使用 `SemaphoreSlim + volatile` 实现，无外部依赖，初始化失败不阻塞组件加载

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
