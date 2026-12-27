# Naciro Music Downloader（Naciro音乐下载器）

C# / .NET 10 的音乐歌单管理与下载工具，支持 **QQ 音乐** 与 **网易云音乐** 两个平台，保留后端库与 WPF 图形界面。

> **声明**：本项目仅供学习研究和测试使用，不用于任何商业目的。如权利人认为本项目侵犯其权益，请通过软件中提供的 QQ（2695369718）告知，我将及时处理。

## 目录结构

```
NaciroMusicDownloader/
├── NaciroMusic.slnx                 解决方案（.NET 10 slnx 格式）
└── src/
    ├── NaciroMusic.Core/            后端库：协议、鉴权、缓存、导出、模型
    │   ├── IMusicClient.cs          平台客户端接口（QQ 音乐 / 网易云音乐共用，上层只依赖它）
    │   ├── Transport.cs             单一端点 musicu.fcg、令牌桶限速、重试
    │   ├── Api.cs                   歌单/曲目解析、QQ 音乐全部接口（QQMusicClient）
    │   ├── Auth.cs                  认证入口：扫码 / 粘贴 Cookie / 读缓存凭证
    │   ├── Auth/                    认证实现
    │   │   ├── AuthStore.cs         登录态编码（QQM0/QQM1 + DPAPI）
    │   │   ├── Accounts.cs          多账号凭证库 accounts/<uin>.bin（session.bin 为当前账号镜像）
    │   │   ├── BrowserLogin.cs      系统默认浏览器独立 profile + CDP 扫码
    │   │   ├── QrLogin.cs           窗口内 QQ 扫码（ptlogin2 → OAuth → QQLogin）
    │   │   ├── WxQrLogin.cs         窗口内微信扫码（qrconnect → Login）
    │   │   └── SessionRefresh.cs    musickey 自动续期（3 天 → 约 90 天）
    │   ├── NetEase/                 网易云音乐实现
    │   │   ├── NetEaseClient.cs     /api 明文接口：搜索、歌单、曲目、播放地址、账号信息
    │   │   ├── NetEaseAuth.cs       网易云凭证（netease/session.bin、Cookie 登录、SessionAlive）
    │   │   ├── NetEaseAccounts.cs   网易云多账号库 netease/accounts/<uid>.bin
    │   │   └── NetEaseBrowserQr.cs  网易云网页二维码（后台无窗口浏览器打开 music.163.com，CDP 截图二维码 + 读 cookie）
    │   ├── Export/Formats.cs        csv/json/jsonl/md/txt/m3u8/xlsx
    │   ├── Update/UpdateChecker.cs 自动更新（GitHub Releases 查询 / 下载 / 解压 / 替换自身）
    │   └── Errors.cs / Cache.cs / Config.cs / Models.cs / Jsonx.cs
    ├── NaciroMusic.Downloader/      下载库
    │   ├── VKey.cs                  QQ 取地址、音质降档、试听判定、HEAD 验证
    │   ├── NetEaseVKey.cs           网易云取播放地址（level 降档、freeTrialInfo 试听判定）
    │   ├── NetEaseSearch.cs         网易云搜索 → Candidate（复用打分/排序）
    │   ├── Fetch.cs                 流式下载、.part、Range 续传、字节核对
    │   ├── Engine.cs                有界队列（容量=并发×3）、按平台分发取地址
    │   ├── Tags.cs                  自实现 ID3v2.3 / FLAC / MP4 标签写入
    │   └── Search.cs / Naming.cs / Bridge.cs
    └── NaciroMusic.Gui/             WPF 三栏图形界面（搜索 / 队列 / 我的歌单）
        ├── Tk/                      自绘三页：SearchView / QueueView / ExportView
        ├── LoginDialog.cs           QQ 扫码 / 微信扫码 / 网易云网页二维码 / 浏览器登录 / 粘贴 Cookie
        ├── AccountMenu.cs           多账号切换浮层
        ├── DownloadCenter.cs        窗口层下载中心（切页不中断）
        ├── AboutDialog.cs / ContactDialog.cs   关于窗口 / 联系作者（QQ 二维码）
        ├── UpdateDialog.cs          自动更新弹窗（询问 → 下载进度 → 立即重启）
        ├── SettingsDialog.cs / ThemeManager.cs  设置窗口（外观三态）/ 主题管理（跟随系统）
        └── MainWindow.cs / SidebarView.cs / Popover.cs / QuickSelect.cs / Theme.cs / Store.cs / Runtime.cs / App.cs
```

三个项目全部 `dotnet build` 通过：**0 warning / 0 error**。

## 运行

```bash
# 编译整个解决方案
cd NaciroMusicDownloader
dotnet build NaciroMusic.slnx

# WPF 图形界面
dotnet run --project src/NaciroMusic.Gui
```

Debug 产物：`src/NaciroMusic.Gui/bin/Debug/net10.0-windows/Naciro Music Downloader.exe`

## 登录

登录窗内直接显示二维码：

- **QQ 扫码**：`ssl.ptlogin2.qq.com/ptqrshow` 取二维码 → 轮询 `ptqrlogin`（`66` 等待 / `67` 待确认 / `65` 过期 / `0` 成功）→ OAuth 取 `code` → `QQConnectLogin.LoginServer/QQLogin` 换 `musickey`，写 `session.bin`。
- **微信扫码**：`open.weixin.qq.com/connect/qrconnect`（`appid=wx48db31d50e334801`，`redirect_uri=https://y.qq.com/portal/wx_redirect.html?login_type=2&surl=https://y.qq.com/`）取 `uuid` → `/connect/qrcode/{uuid}` 取 JPEG → 长轮询 `lp.open.weixin.qq.com/connect/l/qrconnect`（408 等待 / 404 已扫 / 405 带 `wx_code` / 402 过期）→ `music.login.LoginServer/Login`（`comm.tmeLoginType=1`，`param={code, strAppid}`）换 `musickey/openid/refresh_token/refresh_key`，`AuthStore.Save(..., "wxqr")`。
- 保留 **浏览器登录**（系统默认浏览器独立 profile，仅 QQ）与 **粘贴 Cookie** 两条后路。
- 二维码 2 分钟过期，过期后轮询停止、点击遮罩或「刷新二维码」重新获取。

### 网易云音乐

登录窗顶部可切换到「网易云音乐」，二维码直接显示在窗口里，不需要切换软件：

- **网易云网页二维码（默认）**：后台无窗口拉起系统浏览器打开 `https://music.163.com/`，取登录弹窗二维码显示在登录窗内，扫码后自动读取 Cookie 完成登录；二维码失效自动刷新。
- **浏览器登录（后路）**：可见的系统默认浏览器独立 profile 打开 `music.163.com`，登录后 CDP 抓 163.com cookie 保存。
- **粘贴 Cookie**：需要 `music.163.com` 的完整 Cookie（至少含 `MUSIC_U`），保存前会调 account/get 校验账号。
- 网易云实现走 `/api/...` 明文接口（不需要 weapi 加密）：搜索 `POST /api/cloudsearch/pc`；歌单 `POST /api/user/playlist`；歌单曲目 `POST /api/v6/playlist/detail`（超过 1000 首时用 `POST /api/song/detail` 按 `trackIds` 补齐）；播放地址 `POST /api/song/enhance/player/url/v1`（`level`：`hires/lossless/exhigh/standard` + `encodeType`：`flac/mp3`）。
- 权限判断：返回 `freeTrialInfo` 非空表示只给试听片段（需要会员/购买），直接拒绝下载；未登录/非会员下 VIP 歌提示「账号无权获取该曲目（需要会员或购买）」，凭证失效提示「登录已过期，请重新登录」。
- 侧栏账号区上方有「平台：QQ 音乐 ⇄ / 网易云音乐」切换条，切换后三页与下载中心全部使用对应平台（下载队列会清空）。
- 网易云凭证有效期由服务端（MUSIC_U）决定，暂未实现自动续期；失效后提示重新扫码。

### 自动续期

`musickey` 只签发 3 天（`keyExpiresIn=259200`），软件会自动续到约 90 天，正常使用几个月不用重扫：

- `Auth.LoadClient` 加载凭证时距过期不足 24 小时即续期；GUI 每 30 分钟保活定时器触发。
- 接口：`POST https://u6.y.qq.com/cgi-bin/musics.fcg?sign=<zzc_sign(body)>`，`body = {"req1":{"module":"QQConnectLogin.LoginServer","method":"QQLogin","param":{expired_in:7776000, musicid, musickey, openid, access_token, refresh_token, refresh_key?}}}`；`zzc_sign`：MD5 → 头尾取位 → 与 OBF 异或 → 截断 base64 → 去 `\/+` → 前缀 `zzb` 小写。
- 续期后原地刷新内存 cookie，并写回 `session.bin` 与 `accounts/<uin>.bin`。
- 探活 `Auth.SessionAlive` 用 `music.UserInfo.userInfoServer/GetLoginUserInfo`（`1000/104400/104401` 判失效）；vkey 取地址一律用 `guid.txt` 设备号。

### 多账号切换

- 已登录时点左下角账号区弹出账号面板：点另一个账号即切换（歌单缓存按 `uin` 隔离，队列/在途请求重置）。
- 「＋ 登录其他账号…」扫码追加保存并切过去；右侧 `×` 移除单条凭证；「退出当前账号」删除当前凭证并切到剩余最近账号。
- 凭证存 `%APPDATA%\qqmusic-tool\accounts\<uin>.bin`，`session.bin` 始终是当前账号镜像；网易云同理，存在 `netease/accounts\<uid>.bin` 与 `netease/session.bin`。

### 权限提示

- 非会员账号下载会员歌曲会提示「账号无权获取该曲目（需要会员或购买）」，不是登录失效。
- 凭证真正失效时会提示「登录已过期，请重新扫码登录」，不会把可用账号误判踢下线。

## 下载安装

发布包（自包含单文件，.NET 10 运行时与 WPF 全部打进一个 exe，目标机无需安装任何环境，Win10/11 x64）发布在 GitHub Releases：

- **Naciro-Music-Downloader-win-x64.zip** — 解压后双击 `Naciro Music Downloader.exe` 即可运行，内含使用说明

> 各版本下载见仓库的 [Releases](https://github.com/MatthewKansas00/NaciroMusicDownloader/releases) 页面。

### 自动更新

程序**每次启动时静默检查一次**更新：通过 GitHub API 读取仓库最新 Release，与本机版本号比对（`v1.0` → `1.0`，按「主版本 + 连续递增的次版本号」比较）。发现新版本才弹窗询问是否下载，确认后下载 zip、解压并提示「立即重启」完成替换。

- 检查失败（无网络 / 被墙 / API 限流 / 下载失败）一律**静默忽略**，不打扰使用。
- 替换仅在用户点「立即重启」时执行：先把旧 exe 改名，再放入新 exe 并退出重启。
- 当前 exe 目录无写入权限时提示「更新失败」并说明原因，引导到 Releases 页面手动下载。
- 只认正式版（draft / pre-release 不纳入自动更新）。

### 外观 / 深色模式

左侧栏底部新增「设置」项，打开设置窗口可切换「外观」三态：

- **跟随系统**（默认）：按 Windows 系统主题自动切换浅色 / 深色，系统切换时程序实时跟随（无需重启）。
- **浅色** / **深色**：强制使用对应外观。
- 选择会保存到 `gui.json`，下次启动记住。

### 下载队列：暂停 / 继续

- 每行歌曲前有暂停（双竖线）/ 继续（三角形）按钮；队列顶部同一列有「暂停全部 / 开始全部」总开关。
- 暂停会取消当前网络请求并保留 `.part` 文件，恢复时重新获取播放地址后按 HTTP Range 从断点续传；服务端不支持 Range 时自动从头下载。
- 状态文案统一为「正在获取音源 / 排队中 / 下载中 / 正在写入信息 / 已暂停 / 完成 / 失败 / 已存在 / 已取消」。

### 窗口自适应与滚动条

- 三页全部随窗口大小重新布局：左侧栏贴底、歌单列表栏与曲目表按宽度伸缩，搜索框、按钮、队列页顶部按钮贴右对齐。
- 「我的歌单」曲目表与「搜索歌曲」结果表支持滚轮、滚动条按住拖动（1:1 跟手，悬停时加粗加深）。

如需自行构建发布包：

```
dotnet restore src/NaciroMusic.Gui/NaciroMusic.Gui.csproj -r win-x64 --source https://api.nuget.org/v3/index.json
dotnet publish src/NaciroMusic.Gui/NaciroMusic.Gui.csproj -c Release -r win-x64 --self-contained true --no-restore -o dist/win-x64 ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true ^
  -p:DebugType=None -p:DebugSymbols=false -p:SatelliteResourceLanguages=zh-Hans
```

## 数据位置

- 登录态：`%APPDATA%\qqmusic-tool\session.bin`（`QQM1 + DPAPI 密文`，兼容旧 `QQM0`）与 `accounts\<uin>.bin`；网易云为 `netease\session.bin` 与 `netease\accounts\<uid>.bin`（同样格式，独立目录避免 uid/uin 重名冲突）。
- 缓存：`%APPDATA%\qqmusic-tool\cache`（歌单/曲目缓存按账号隔离）。
- 浏览器配置：`%APPDATA%\qqmusic-tool\browser\`（浏览器登录的临时 profile，登录完成后尽力删除，不持久化明文 Cookie）。
- 更新临时目录：`%APPDATA%\qqmusic-tool\_update\`（下载的更新包与解压产物，替换完成后删除）。
- 日志：`%APPDATA%\qqmusic-tool\debug.log`。
- GUI 偏好：`%APPDATA%\qqmusic-tool\gui.json`（含外观主题 `theme`：`system` / `light` / `dark`）。
- 默认目录：`音乐\QQ音乐下载` / `音乐\QQ音乐歌单导出`。

## 第三方依赖

- 无 NuGet 第三方包。XLSX 用内置 `System.IO.Compression` + `System.Xml.Linq` 生成；标签写入自实现二进制格式，不依赖 TagLib#；GBK 解码用 .NET 内置的 `System.Text.Encoding.CodePages`。

## 高级 / 调试选项

以下环境变量仅面向高级用户与开发调试，正常使用无需设置，均有合理默认值：

| 变量 | 作用 | 默认 |
| --- | --- | --- |
| `QQM_HOME` | 整体覆盖数据目录（默认 `%APPDATA%\qqmusic-tool`） | 未设置 |
| `QQM_RPS` / `QQM_BURST` | 请求限速（每秒请求数 / 突发令牌） | `4` / `8` |
| `QQM_TIMEOUT` / `QQM_RETRIES` | 单次请求超时（秒）/ 重试次数 | `20` / `3` |
| `QQM_PAGE` / `QQM_PLAYLIST_PAGE` | 歌单/曲目分页大小 | `200` / `100` |
| `QQM_SOFTWARE_RENDER` | 设为 `1` 时强制 WPF 软件渲染（仅供自动化截图/远程桌面抓图） | 未设置 |
| `QQM_DUMP_SCENE` | 设为文件路径时，把自绘控件一帧的绘制指令导出成文本（调试用） | 未设置 |

## 许可证与声明

本项目采用 [MIT License](LICENSE) 开源。

- **本项目仅供学习研究和测试使用，不用于任何商业目的。**
- **如权利人认为本项目侵犯其权益，请通过软件中提供的 QQ（2695369718）告知，我将及时处理。**
