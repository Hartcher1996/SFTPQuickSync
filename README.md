# SFTPQuickSync — Windows SFTP 静态博客同步工具

基于 WPF (.NET 8) 开发的 Windows 桌面 SFTP 文件同步工具，专为静态博客产物推送场景设计。对标 Rclone 的 SSH/SFTP 本地推送功能，但更轻量、更聚焦。

## 适用场景

- 静态博客（Hexo / Astro / Hugo / VuePress 等）构建产物推送到远端服务器
- 每次构建刷新所有文件时间戳，传统时间戳对比失效 → 使用 **SHA256 内容哈希** 精准识别变更
- 大文件断点续传，弱网环境也能继续
- 远端自动清理"本地已删除"的文件，保持镜像一致

## 技术栈

| 组件 | 技术选型 |
|------|----------|
| UI 框架 | WPF (C# .NET 8) |
| SFTP 库 | SSH.NET 2026.0.0 (NuGet) |
| 加密 PEM 生成 | BouncyCastle.Cryptography 2.4.0 |
| 配置持久化 | System.Text.Json → profiles.json |
| 并发控制 | SemaphoreSlim + CancellationToken + ObjectPool |
| 增量校验 | SHA256 内容哈希清单（manifests/{方案名}.json） |

## 核心功能

| 功能 | 说明 |
|------|------|
| 多方案管理 | 新建/删除/切换方案，配置自动保存（无保存按钮） |
| SHA256 增量校验 | 默认开启，仅上传内容真正变化的文件（适合博客构建场景） |
| 多线程并发上传 | 按文件大小降序 + 动态负载均衡分区，默认 4 线程 |
| 断点续传 | 远端文件小于本地时从断点续传，尾部 4KB SHA256 校验保证一致性 |
| 远端清理 | 自动删除"远端有但本地没有"的文件 + 清理空目录 |
| 自定义忽略规则 | 类 .gitignore 简化语法（支持 `*` / `?` / `**` / `dir/` / `/root/`） |
| DryRun 预览 | 只打印日志不真实上传，含上传/跳过/删除预览 |
| 私钥认证 | 私钥优先，密码回退 |
| 测试连通 | 独立的连通性测试按钮，10 秒超时 |
| 全局异常兜底 | 三路未处理异常捕获，写入 crashes/ 目录不崩溃 |

## 编译运行

### 前置要求
- .NET 8 SDK（开发编译需要；运行发布版仅需 Desktop Runtime）
- Windows 10/11 x64

### 开发调试
```bash
cd SFTPQuickSync
dotnet build
dotnet run
```

### 发布为单文件 exe
```bash
cd SFTPQuickSync
dotnet publish -c Release
```

产物路径：`bin\Release\net8.0-windows\win-x64\publish\SFTPQuickSync.exe`（约 6 MB，单文件）

> **运行时前置**：用户机器需预装 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)。双击 exe 即可运行，无需解压。

## 目录结构

```
SFTPQuickSync/
├── README.md                          # 本文档
├── sftpquicksync-ui-mockup.html       # UI 设计原型
└── SFTPQuickSync/                     # 项目目录
    ├── SFTPQuickSync.csproj           # 项目文件（含发布配置）
    ├── App.xaml / App.xaml.cs         # 应用入口 + 全局样式 + 三路异常兜底
    ├── MainWindow.xaml / .cs          # 主窗口（无标题栏/圆角/三栏布局）
    ├── app.manifest                   # 应用清单（asInvoker）
    ├── AssemblyInfo.cs                # 程序集信息
    ├── Models/
    │   └── SyncProfile.cs             # 方案数据模型（INotifyPropertyChanged）
    ├── Services/
    │   ├── SftpSyncService.cs         # SFTP 同步引擎（核心 ~640 行）
    │   ├── ProfileStorage.cs          # 配置静默读写（debounce + 原子写）
    │   ├── IgnoreMatcher.cs           # .gitignore 简化语法匹配器
    │   ├── Logger.cs                  # 线程安全分级日志
    │   └── RangeObservableCollection.cs # 批量通知 ObservableCollection
    ├── ViewModels/
    │   ├── MainViewModel.cs           # 主窗口 ViewModel
    │   └── RelayCommand.cs            # ICommand 实现
    └── Converters/
        └── Converters.cs              # 值转换器（含 BrushCache 静态缓存）
```

### 运行时自动生成

程序首次运行会在 exe 同目录创建：
- `profiles.json` — 配置文件（含多方案）
- `profiles.json.bak0~2` — 配置回滚备份
- `manifests/{方案名}.json` — 每个方案的内容哈希清单
- `crashes/` — 异常日志（仅出错时生成）

## 同步流程

1. **校验本地目录** + 解析忽略规则
2. **探活连接**（单独一个 SftpClient 测认证）→ 创建 ObjectPool
3. **递归扫描本地**（应用忽略规则）→ 按大小降序排序
4. **扫描远端**（递归 ListDirectory，建立 `相对路径 → 远端大小` 映射）
5. **加载 manifest**（上次的 SHA256 清单）
6. **多线程上传**（Partitioner 动态负载均衡）：
   - 计算本地 SHA256
   - 内容哈希命中 + 远端完整 → **跳过**
   - 内容变了或远端缺失 → 上传（断点续传优先，尾部 4KB 校验）
   - DryRun 模式只打印不真传
7. **manifest 清理 + 原子保存**（TrimTo 当前文件集，避免无限增长）
8. **远端清理**：删除"远端有但本地没有"的文件 + 后序递归清空目录

## UI 布局

| 区域 | 功能说明 |
|------|----------|
| 标题栏 | 软件名 + v1.0 徽章 + 最小化/最大化/关闭按钮（自绘，无系统边框） |
| 工具栏 | 方案下拉选择 + 新建/删除方案 + 运行状态指示灯（脉冲动画） |
| 左栏 | SFTP 连接参数：方案名/主机/端口/用户名 + 密码/私钥认证切换 + 浏览私钥 |
| 右栏 | 同步策略：本地目录(浏览)/远程目录 + 并发线程(1-32) + 断点续传/DryRun + 忽略规则 |
| 操作栏 | 测试连通 + 停止任务/开始推送（运行时切换文字和颜色） |
| 日志控制台 | 标题 + 计数 + 清空按钮 + 分级彩色日志（info/upload/done/warn/error/skip） |

## 配色方案

定义在 `App.xaml` 中，对照 HTML 原型 CSS 变量：

| 变量 | 色值 | 用途 |
|------|------|------|
| Accent | `#6d5ef8` | 主色调（按钮/高亮/品牌图标） |
| Success | `#10b981` | 成功状态/完成日志 |
| Warning | `#f59e0b` | 警告日志/运行中按钮 |
| Danger | `#ef4444` | 错误日志/删除按钮 |
| BgTitleBar | `#1a1d29` | 标题栏深色背景 |
| BgLog | `#0d1117` | 日志区深色背景 |
| BgContent | `#f4f5f8` | 内容区浅灰背景 |

## 日志等级配色

| 等级 | 颜色 | 用途 |
|------|------|------|
| INFO | `#60a5fa` (蓝) | 连接/扫描/配置信息 |
| UPLOAD | `#c084fc` (紫) | 文件上传进度 |
| DONE | `#10b981` (绿) | 上传完成/同步完成 |
| WARN | `#f59e0b` (橙) | 警告/跳过/取消 |
| ERROR | `#ef4444` (红) | 错误/异常 |
| SKIP | `#8b90a0` (灰) | 文件跳过/忽略 |

## 版本

**v1.0.0** — 首个正式版
