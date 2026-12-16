# AutoNTP — Windows 时间自动同步工具（安装程序）

适用于 Windows 7 及以上（32/64 位）。单文件安装程序，使用系统自带的 .NET Framework 4.0，无需额外运行时。

## 下载

- 最新版安装程序：见本仓库的 [Releases](../../releases) 页面，下载 `AutoNTP.exe`。
- 也可下载源码后运行 `build.cmd` 自行编译（需要 .NET Framework 4.x 自带的 `csc.exe`）。

## 功能特点

- 双击 `AutoNTP.exe` 即打开图形安装程序，点击“安装”即可完成。
- 安装后**后台静默运行**，不显示任何窗口；每次开机/登录自动同步系统时间。
- 内置多个公共 NTP 服务器（阿里云、国家授时中心、Cloudflare、NTP Pool 等），自动优选并故障切换。
- NTP 全部失败时，静默获取 `time.is` 网页时间校准系统时间。
- 使用 XML 注册计划任务（不写 `StartBoundary`），**即使系统时间被改早也不会失效**。
- 带“控制面板 → 程序和功能”卸载项，可一键卸载并恢复 Windows Time 服务。

## 安装

1. 把 `AutoNTP.exe` 放到任意目录。
2. **双击运行**，弹出安装窗口（带 UAC 管理员提权），点击 **“安装”**。
3. 安装完成，程序自动：
   - 复制到 `C:\Program Files\AutoNTP\AutoNTP.exe`
   - 写入 NTP 服务器配置 `C:\ProgramData\AutoNTP\AutoNTP.config`
   - 创建开机自启（见下）
   - 注册“控制面板 → 程序和功能”卸载项
   - 立即同步一次系统时间
4. 安装后**无任何界面**：每次开机时由计划任务在后台静默运行 `AutoNTP.exe /sync /quiet`，不弹窗、不显示控制台。

## 开机自动运行机制（双保险，均静默）

| 任务 | 触发 | 账户 | 说明 |
|------|------|------|------|
| `AutoNTP Time Sync` | 系统启动（延迟 1 分钟，等网络就绪） | SYSTEM | 开机即同步，不需要用户登录 |
| `AutoNTP Time Sync Logon` | 用户登录 | 当前用户，最高权限 | 登录后再同步一次，无需 UAC |

> 程序带管理员清单，但由计划任务以最高权限启动时**不会弹出 UAC**，完全静默。
>
> **重要（时钟被改早也能同步）**：两个计划任务都用 XML 注册，触发器中**不写 `StartBoundary`**，
> 并且关闭了“使用电池时不启动”“空闲才启动”等限制。这样即使用户把系统日期改到很早以前，
> 触发器也不会落在“未来”而失效——`schtasks /create` 默认会把安装当天日期写入
> `StartBoundary`，这正是“改时间后开机不同步”的原因。

## 同步逻辑

1. 依次查询内置 NTP 服务器，按 **stratum 低 + 往返延迟低** 选择最优服务器；
2. 用当前系统时间 + 测量偏移量校正时间，并再次校验（偏差 > 1.5 秒则重试）；
3. 最多重试 6 轮（每次间隔 8 秒），以应对开机时网络尚未就绪；
4. **若 NTP 全部失败**，自动进入 time.is 回退：在后台静默访问 `https://time.is/`（不打开浏览器窗口），读取服务器时间并校准系统时间，最多尝试 3 次。

### 内置 NTP 服务器

| 服务器 | 说明 | 实测 (2026-12-16) |
|--------|------|------------------|
| `ntp.aliyun.com` | 阿里云公共 NTP | ✅ ~25 ms，stratum 2 |
| `ntp1.aliyun.com` | 阿里云备用 | ✅ ~35 ms |
| `ntp.ntsc.ac.cn` | 中科院国家授时中心 | ✅ 间歇可达 |
| `time.cloudflare.com` | Cloudflare Anycast（官方免费 NTP） | ✅ |
| `cn.pool.ntp.org` | NTP Pool 中国区官方池 | ✅ |
| `pool.ntp.org` | NTP Pool 全球池 | ✅ |
| `time.windows.com` | 微软（最后兜底） | ⚠️ 偶发超时 |

来源：https://www.ntppool.org/zone/cn 、https://www.ntppool.org/zone/asia 、
https://developers.cloudflare.com/time-services/ntp/usage/ ，并实测 UDP 123 可达性。

修改服务器：编辑 `C:\ProgramData\AutoNTP\AutoNTP.config`（每行一个地址）。

## 命令行

| 参数 | 说明 |
|------|------|
| （无参数） | 打开安装窗口（源文件）；安装副本无参数则静默同步 |
| `/install` | 安装；配合 `/quiet` 完全静默（无窗口，供脚本使用） |
| `/sync` | 立即同步（后台静默，含 NTP 重试与 time.is 回退） |
| `/timeis` | 仅用 time.is 网页时间校准 |
| `/status` | 弹出状态窗口（安装状态、任务、日志） |
| `/uninstall` | 卸载 |
| `/server <地址>` | 安装时指定自定义 NTP 服务器 |

## 卸载

- “控制面板 → 程序和功能”中找到 **AutoNTP 时间自动同步工具** 卸载；或
- 管理员运行 `"C:\Program Files\AutoNTP\AutoNTP.exe" /uninstall`

会删除两个计划任务、安装目录、配置与日志，并恢复 Windows Time 服务。

## 行为说明

- 安装时禁用系统自带的 Windows Time 服务（避免它开机时用 `time.windows.com` 覆盖同步结果）；卸载时恢复。
- 安装时若时区不是中国标准时间（UTC+8），会自动改为 `China Standard Time`。
- 日志：`C:\ProgramData\AutoNTP\AutoNTP.log`。
- time.is 回退使用其网页 HTTP `Date` 响应头（原子钟同步的服务器时间，精确到秒），不打开浏览器；若需毫秒级精度请依赖 NTP。

## 编译源码

```cmd
csc.exe /nologo /target:winexe /optimize+ /platform:anycpu ^
  /win32manifest:AutoNTP.manifest ^
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.ServiceProcess.dll ^
  /out:AutoNTP.exe AutoNTP.cs
```

（csc.exe 位于 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\`）
