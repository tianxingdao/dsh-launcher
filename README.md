# DSH Launcher

<p>
  <img alt="Platform" src="https://img.shields.io/badge/Platform-Windows-0078D6?style=flat&logo=windows&logoColor=white">
  <img alt="Runtime" src="https://img.shields.io/badge/.NET%20Framework-4.x-512BD4?style=flat&logo=dotnet&logoColor=white">
  <img alt="pnpm" src="https://img.shields.io/badge/pnpm-required-F69220?style=flat&logo=pnpm&logoColor=white">
  <img alt="Node.js" src="https://img.shields.io/badge/Node.js-required-339933?style=flat&logo=node.js&logoColor=white">
  <img alt="License" src="https://img.shields.io/badge/License-MIT-green?style=flat">
</p>

原生 WinForms 小工具（单文件 `DSHLauncher.exe`，无控制台、无需安装），用来管理本机 [`dsh`](https://github.com/deepseek-ai/dsh) 的 web 服务：**看状态 / 启动 / 重启 / 关闭 / 更新 dsh / 选择绑定网卡**，并把带 token 的访问地址取出来。

双击 `DSHLauncher.exe` 即可。

![界面](preview.png)

## 功能

- **状态卡**：● 绿=运行中（PID、端口、监听地址、带 token 的地址）／● 橙=启动中／● 灰=未运行，每 1.5 秒自动刷新，日志区显示最后 14 行
- **启动 / 重启 / 关闭**：按当前配置拉起 `dsh web --no-open`；关闭时先杀整棵进程树，不留孤儿进程
- **更新 dsh**：走 pnpm 全局更新，先停后更、完成后 `dsh --version` 自检，原来在运行中的会自动重新拉起；支持「稳定（@latest）／预览（@next）」通道切换
- **绑定网卡**：下拉列出本机所有可绑定的单播地址（`172.26.x.x · 以太网` 这种），选中即记住；LAN 访问时自动补 `--trusted-host`，避免被 dsh 的浏览器信任栅栏拦截
- **打开界面 / 复制地址**：从启动日志里抓出带 launch token 的 URL，一键开浏览器或进剪贴板
- **配置持久化**：工作目录 / 端口 / 绑定网卡 / 自动打开浏览器，改动即时写入 `launcher.json`，下次打开自动恢复
- **单实例**：已经在跑时再双击只会把旧窗口叫到前面，不会开出第二个把配置写乱
- **无界面模式**：`--status` / `--stop`，适合做快捷方式或计划任务

## 环境要求

| 依赖 | 说明 |
| --- | --- |
| Windows 10/11 | .NET Framework 4.x WinForms，系统自带，无需安装运行时 |
| Node.js | PATH 里能找到 `node.exe` 即可 |
| pnpm | 全局安装路径从 pnpm 的 `dsh.CMD` shim、`PNPM_HOME` 或 PATH 推断 |
| `@deepseek-ai/dsh` | 已通过 pnpm 全局安装（启动器的「更新」按钮负责装/升级） |

> ⚠️ **当前版本含个别机器专用的兜底路径**（作者机器的 pnpm 全局目录、mise 的 node 安装目录），换机器时如果提示找不到 pnpm / node，先在源码里搜 `D:\software` 把这些兜底候选改掉或删掉——主路径（shim / PNPM_HOME / PATH）不依赖它们。

## 快速开始

1. 装好 [Node.js](https://nodejs.org/) 和 pnpm，然后全局安装 dsh：

   ```bash
   pnpm add -g @deepseek-ai/dsh@latest --node-linker=hoisted
   ```

2. 下载 `DSHLauncher.exe`（连同 `DSHLauncher.ico`），放到任意目录，双击运行。
3. 在界面里设置工作目录和端口，点「启动」。
4. 点「打开界面」或「复制地址」，把带 token 的 URL 发给本机或局域网设备。

## 命令行模式

```powershell
DSHLauncher.exe --status   # 输出 {"running":true,"pid":46444,"port":3080,"listen":"127.0.0.1"}；未运行时退出码 3
DSHLauncher.exe --stop     # 结束实例；成功退出码 0
```

## 更新 dsh 的两个关键点

**为什么必须带 `--node-linker=hoisted`**：pnpm 11 默认的 isolated（符号链接）结构下，dsh 的原生绑定和插件会解析失败，表现为 `host preparation failed: No usable native binding found` 或启动后一堆 warn。用 hoisted 平铺安装才干净。

**为什么有「更新通道」**：npm 的 `@latest` 是 dist-tag，不是「最新版本号」——官方发 rc 版时只推 `next` 标签，所以 GitHub release 里能看到的 rc 版用 `@latest` 拉不到。启动器在 `@latest` / `@next` 之间切换；没存过通道时会自动跟着已装版本走（装的是 `-rc`/`-alpha` 就默认停在预览通道），避免一点更新就被降回稳定版。

## 实现要点

- **状态探测用 `netstat -ano -p TCP` 按端口找 LISTENING 的 PID**，再用 WMI 命令行匹配交叉确认。只用进程枚举不可靠：部分受限会话里看不到 dsh 的 node 进程，会「明明在跑却显示未运行」。
- **token 只能从启动日志里抓**：`dsh web` 每次启动随机生成 launch token 并打印在日志里，所以由本程序启动的实例可以直接「打开界面」；不是本程序启动的实例拿不到 token，界面会提示从它自己的控制台复制。
- **进程匹配只认**「`node.exe` 后面紧跟 `@deepseek-ai/dsh/lib/bin.js web`」的命令行，不会误杀其它 node 进程。
- **关闭进程不用 `taskkill`**：直接 `OpenProcess + TerminateProcess` 按父子关系杀整棵树，`taskkill` 只作兜底——部分进程对 `taskkill`/WMI 报「没有找到进程」，原生 API 可以正常终止。
- **日志文件被占用时自动换名**：有程序长期 tail `dsh-web.log` 时重定向会失败、dsh 起不来，此时自动改写到带时间戳的新文件并自动清理旧的。
- **绑定网卡时自动补两个 `--trusted-host`**：dsh 的浏览器信任栅栏只认已知的 authority，不加的话从 `http://<IP>:<端口>` 打开会被拦。dsh 只接受具体的本机地址、不接受 `0.0.0.0`，所以下拉里不会出现通配地址。
- **所有异常都写进 `launcher-error.log`**：UI 线程 / 定时器 / 后台探测各自兜住，不会弹 .NET 崩溃框。
- 正常运行不需要管理员；只有结束「更高权限启动的 dsh」时才需要，届时弹窗询问后自动提权重试。

## 配置文件

`launcher.json`（自动生成，与 exe 同目录）：

```json
{
  "workdir": "D:\\work\\dsh",
  "port": 3080,
  "host": "",
  "autoOpen": true,
  "channel": "latest"
}
```

`host` 为空表示默认（127.0.0.1，仅本机）；填某个本机 IP 就绑定到它。

## 运行时产生的文件

```
dsh-web.log             dsh web 的 stdout（token 行在这里）
dsh-web.err.log         dsh web 的 stderr
dsh-web-<时间戳>.log     日志文件被占用时的替代名（自动清理旧的）
launcher-error.log      启动器自身的异常记录
dsh-update.log          最近一次「更新 dsh」的完整输出
```

## 从源码编译

只需要 .NET Framework 自带的 `csc.exe`，无任何第三方依赖：

```powershell
& "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe" `
  /nologo /target:winexe /codepage:65001 /optimize+ `
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll `
  /resource:DSHLauncher.ico,DSHLauncher.ico `
  /out:DSHLauncher.exe DSHLauncher.cs
```

> 源码是 UTF-8 **带 BOM**，改代码时别把 BOM 去掉，否则中文会乱码。

## License

MIT
