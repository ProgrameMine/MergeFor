# MergeFor 开发约定

## 版本号规则（强制）

**每次改动都必须递增版本号。** VSIX 安装器通过比对 `Identity/@Version` 判断是否覆盖已安装版本；
版本号不变时安装会被跳过，用户装到的仍是旧版。

每次发版需要同步更新以下**三处**，缺一不可：

| 文件 | 字段 | 说明 |
|------|------|------|
| `MergeFor.csproj` | `<Version>` | 驱动生成清单的版本 |
| `MergeFor.csproj` | `<AssemblyVersion>` / `<FileVersion>` | 程序集版本，建议与上面保持一致 |
| `source.extension.vsixmanifest` | `Identity/@Version` | 源清单，需与代码一致 |

> 注意：`MergeForExtension.ExtensionConfiguration.Metadata.version` 使用
> `this.ExtensionAssemblyVersion`，无需手动改动，但必须保证 `AssemblyVersion` 已递增。

### 递增约定

采用语义化版本 `主.次.修订`：

- **修订号**（1.3.0 → 1.3.1）：缺陷修复、提示文案、文档
- **次版本号**（1.3.1 → 1.4.0）：新增功能、行为变更
- **主版本号**：不兼容的配置格式或架构变更

### 发布前自检

```powershell
# 确认三处版本一致且高于上一版
Select-String -Path MergeFor.csproj -Pattern '<Version>|<AssemblyVersion>'
Select-String -Path source.extension.vsixmanifest -Pattern 'Identity Id'
Select-String -Path bin\Debug\net8.0-windows8.0\extension.vsixmanifest -Pattern 'Identity Id'
```

生成的 `extension.vsixmanifest` 版本应为 `{Version}.0`（如 1.3.1.0），
且必须与源清单的 `{Version}`（1.3.1）对应。

## 构建

```powershell
dotnet build MergeFor.csproj
```

产物：`bin\Debug\net8.0-windows8.0\MergeFor.vsix`

需要联网还原 NuGet 包；沙箱内构建需提权。

> **只改版本号时必须用 `dotnet build MergeFor.csproj -t:Rebuild`。**
> 增量构建不会重新生成 vsix，产物里仍是旧版本号，
> 安装时会因版本未变被跳过（表现为"装了没生效"）。
> 用 `scripts/verify-version.ps1` 可校验产物版本是否真的更新了。

## 代码约定

- Git 调用一律通过 `GitService`，使用 `ArgumentList` 逐参数追加，禁止字符串拼接命令
- 认证凭据只能经 `BuildAuthEnvironment` 注入环境变量，**不得**放进命令行参数
- 同步流程中的失败必须显式处理并计入结果，不得静默忽略
- 面向用户的错误信息通过 `DescribeGitFailure` 翻译，不要直接抛 git 英文原文
