# UnityProject-Update

面向 Unity Windows x64 独立游戏的增量更新组件。每个项目使用独立的更新服务目录、签名密钥、版本历史和访问地址。客户端可以在任意场景检查更新，也可以接入自己的 UI。

| 组件 | 作用 |
| --- | --- |
| [UnityPackage](UnityPackage) | UPM 包，包含运行时、可选更新提示和编辑器发布窗口 |
| [ProjectUpdate.unitypackage](dist/ProjectUpdate.unitypackage) | 可直接导入 Assets 的 Unity 导出包 |
| [server](server) | Python 分发服务、版本切换、更新说明、传输统计与管理网页 |
| [updater-src](updater-src) | Windows 独立替换器，等待游戏退出、备份旧版、切换文件并重新启动 |
| [tools](tools) | 初始化、命令行发布、首安装包生成、差量分析 |
| [tests](tests) | 独立服务测试与 Unity 导出包一致性检查 |

## 接入一个项目

在发布机上准备 Python 3.10+、OpenSSL 和 .NET 10 SDK。Unity 工程使用 Windows x64 构建目标，下面的命令在本仓库根目录执行。仓库放在游戏工程外。首次验证推荐使用两个本地版本。

### 1. 安装 Unity 客户端

以下方式任选一种，避免重复编译。

- 在 Package Manager 选择 **Install package from disk**，选择本仓库的 `UnityPackage/package.json`。也可用 Git URL 安装 `https://github.com/lin081511/UnityProject-Update.git?path=/UnityPackage`。
- 在 Package Manager 安装 `com.unity.nuget.newtonsoft-json` 3.2.2，然后双击 `dist/ProjectUpdate.unitypackage`。保持 Unity 内置的 IMGUI 和 JSON Serialize 模块开启。

自定义程序集可引用 `ProjectUpdate`。在一个常驻物体上挂载 `ProjectUpdate.UpdateBootstrap`，勾选 `checkOnStart`。它使用 IMGUI 显示可选更新提示。编辑器只预览，实际安装在 Windows Player 中进行。使用自己的界面时可省略此组件。

### 2. 初始化更新服务

```powershell
python tools/init_project.py "D:\Games\Example" --port 8787
python server/server.py
```

参数是含有 Assets 和 ProjectSettings 的 Unity 工程根目录。也可以双击 `start_server.cmd` 启动服务。管理页默认位于 [http://127.0.0.1:8787/admin](http://127.0.0.1:8787/admin)。未启用版本时客户端检查返回 HTTP 204。

初始化会生成以下文件。

| 文件 | 用途 |
| --- | --- |
| `server/keys/updater_priv.pem` | 本项目独立的 RSA 签名私钥。请离线备份，限制读取权限，禁止放入 Unity 或提交 Git |
| `server/config.json` | 监听地址、端口、平台、当前版本及分块配置 |
| 游戏工程的 `Assets/Resources/ProjectUpdateSettings.json` | 客户端访问地址、签名公钥模数、并发数和超时。随游戏工程及 Unity 生成的 meta 一起提交 |
| 游戏工程的 `UserSettings/ProjectUpdate.local.txt` | 编辑器定位发布工具的本机路径。换发布机后恢复密钥并重新初始化，不提交此文件 |

重复初始化会复用既有密钥。若工程已有其他公钥，初始化会停止。发布机找不到 OpenSSL 时可设置环境变量 `OPENSSL_BIN` 指向可执行文件。

### 3. 发布首版与增量版

在 Unity 菜单 **Tools → Project Update → Build and Publish** 中检查工具链，填写三段数字版本号和更新说明，选择直接发布或仅预置。构建使用当前产品名和已启用的场景。重复版本号会被拒绝。也可使用已有的纯净构建目录，确保 Player 版本号与发布版本一致。

```powershell
python tools/publish.py "D:\Builds\1.0.0" 1.0.0 --set-latest
python tools/prepare_install.py 1.0.0 "D:\Installs\Example"
```

第二条命令会构建独立替换器并生成带有 `updater/updater.exe` 的首装目录。目标目录必须尚不存在。把完整首装目录交给玩家，玩家无需另外安装 Python 或 .NET。只分发原始 Unity 构建会缺少替换器。

修改游戏并构建 1.0.1，保持游戏主程序名一致。

```powershell
python tools/publish.py "D:\Builds\1.0.1" 1.0.1 --set-latest
python tools/inspect_incremental.py 1.0.0 1.0.1 --detail
```

从首装目录启动游戏，确认更新后会下载差异块、拼装并校验文件，退出后由独立替换器切换版本并重启。省略 `--set-latest` 可先预置版本，随后从管理页启用。管理页也能切回已发布的旧版本。切换以服务端当前版本为准，允许回退。

**安装目录应当只放游戏文件。** 替换器会将旧游戏内容移入 `versions/`，只保留最近一次备份。存档建议写到 `Application.persistentDataPath`。不要使用安装目录作为后续发布源。预留可写空间供完整新版本和临时块缓存使用。

## 多项目与部署

第二个项目使用另一份干净的仓库，以不同端口初始化。不要从已有项目复制密钥、包体或已绑定的客户端配置。该设计每个服务进程只服务一个产品，多个项目可并行运行。

```powershell
python tools/init_project.py "D:\Games\Other" --port 8790 --url https://updates.example.org
python server/server.py
```

`--url` 指定玩家可访问的分发地址，打包前必须配置好。默认回环地址只适用于本机测试。局域网可将 server/config.json 中的 host 设为 `0.0.0.0`，并将客户端地址配置为服务器的实际局域网地址。播放器需允许相应的网络协议，正式发布建议使用 HTTPS。

管理端无账号系统，仅接受来自 127.0.0.1 的请求。使用反向代理时只转发客户端需要的 `/api/manifest` 和 `/files/`，保留 Range 请求头，禁止代理 `/admin`、配置文件、密钥目录或仓库根目录。服务端签名覆盖清单，客户端强制验签并逐文件校验 SHA-256。更新说明仅用于显示。

## 自定义界面与测试

运行时从 Unity 主线程调用 `UpdateFlow.ProbeAsync()`，检查 `HasUpdate`。再调用 `ScanAsync(manifest, currentVersion)` 获取 `DownloadBytes` 和复用统计。用户确认后调用 `StageAsync`，成功后调用 `ApplyAndRestart`。进度回调可能来自工作线程，更新 Unity UI 前需回到主线程。一次只运行一条更新流程。

```powershell
python tests/smoke.py
python tests/check_package.py
```

服务测试在临时目录生成测试密钥和两份模拟包，不接触现有发布数据。第二条命令检查导出包与当前源码及 GUID。更新 Unity 源码后，可将 Runtime、Editor 及其 meta 复制到干净工程的 Assets/ProjectUpdate，使用 Unity Export Package 导出该目录，关闭额外依赖收集，再运行一致性检查。

分块分析工具 `tools/cdc_tune.py` 另需 NumPy。客户端和服务端的分块参数必须保持一致。当前仅覆盖 Windows x64 桌面端，未实现移动端、WebGL 或其他系统的文件替换。
