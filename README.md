# PICO 虚拟屏守护

Windows 桌面辅助工具。PICO 互联已经连接、Windows 又没有可用的实体显示器时，启动一块 MttVDD 虚拟屏。虚拟屏**继承关屏前最后一块实体主屏的分辨率和刷新率**，不是固定 4K 90Hz，也不是 Windows 的「复制」投影模式。支持时会为虚拟屏启用 Windows HDR。

## 一键安装（推荐）

1. 从 [GitHub Releases](https://github.com/wliked69/pico-headless-display/releases) 下载 `PicoHeadlessSetup-…-win-x64.exe`。
2. 保持实体主屏亮着，退出电脑端 PICO 互联（包括系统托盘）。双击 EXE，允许 Windows 管理员授权，在窗口里确认安装。
3. 安装器自动复用兼容的 MttVDD 驱动，或从包内离线安装上游签名版，然后配置守护。若提示重启，请在方便时重启；不会自动重启。

需要 Windows 11 23H2 或更新版本（x64）和已安装的 PICO 互联。不需要 Python、外部 .NET 下载或手动运行 PowerShell。安装器本身未签名，内嵌驱动保留原上游签名；不关闭 Windows 防护或签名检查。会保留受保护的旧守护二进制作为更新备份，不覆盖其他帐户或无法验证的同名任务。

## 手动 ZIP（可选）

1. 使用 Windows 11 23H2 或更新版本（x64），先安装 [VirtualDrivers MttVDD 25.7.23 的上游签名驱动](https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/tag/25.7.23)。只保留一个 `MttVDD` 设备，需要重启时先按驱动安装提示重启。不要为了安装关闭驱动签名检查或内存完整性。这个包不包含驱动或 PICO 软件。
2. 解压本项目 Release 的 Windows x64 ZIP 至普通目录。主屏点亮并保持物理主屏；若有多块屏选「扩展」，不要选「复制」。在同一个 Windows 用户的 64 位 Windows PowerShell 中可先**只读预检**：

   ```powershell
   .\Install.ps1 -CheckOnly
   ```

3. 退出头显连接，从**管理员 Windows PowerShell** 运行 ` .\Install.ps1`。默认读取 PICO Connect TMP；普通版可试 `-Edition Standard`，但其日志协议未做真机验证。若 DP 关屏后 Windows 仍保留一条不可用的显示路径，可在主屏点亮时加 `-ProbeDisplayPortPower` 校准，先配合 `-CheckOnly` 检查。

安装器创建一个当前用户登录时运行的守护任务。安装期间专用的 MttVDD 配置存放在 `%ProgramFiles%\PicoHeadlessDisplay\vdd`，原有驱动配置文件不动。安装器备份 MttVDD 的配置目录指向，卸载会还原。不要在安装期间用其他软件同时管理这块 MttVDD。为避免争用，检测到旧守护时会拒绝覆盖安装。

## 使用

- 平时不多开一块虚拟屏。连接 PICO 后关闭实体屏，守护会把最后记录的实体主屏模式写入 MttVDD，再启动一块虚拟屏。比如关屏前是 `2560×1440 @ 144 Hz`，就请求同一个模式；分数刷新率按驱动的精度写入。若 Windows 或驱动选了别的模式，日志会记下实际值，不会假报成功。
- 直接关屏**仍可能需要重连**。需要先切画面时，打开 `Prepare.cmd`，在头显选 `VDD by MTT` 并看到画面，再关实体屏。这个按钮不是自动触发虚拟屏的前置条件。
- 实体屏恢复后，守护等待 PICO 确认只在串流安装时识别的实体屏，再回收不在用的虚拟屏。必要时先在头显选回实体屏。如果 Windows 已经收掉第二桌面，守护会等会话结束再停驱动，以免无谓重建显示拓扑。
- `Status.cmd` 查看当前显示模式；本地 `guard.log` 记录检测结果和模式。虚拟屏的刷新率和 HDR 不等于头显的串流帧率和 HDR 编码规格。

## 卸载与验证范围

点亮实体屏，退出 PICO 会话并等虚拟屏回收，再以管理员运行 ` .\Uninstall.ps1`。它只卸载本工具并恢复原配置路径，不删除第三方驱动。

会话检测基于已验证的 PICO Connect TMP 20.6.7 本地 SDK 日志；格式未知时会保守地不切换。该预览已执行自动化检查和实机只读模式读取，未完成所有显示器、驱动版本或关开屏组合的端到端验证。工具不发送日志、不读取配对凭据，也不捆绑任何用户的本机配置或日志。

开发：在 Windows x64 运行 ` .\Build.ps1`。它编译守护、诊断和安装程序，核对上游驱动 SHA-256 及签名，并在 `dist` 生成 EXE、ZIP 和校验。可用 `-DriverArchive` 指向本地官方驱动包，避免构建时联网。安装程序和守护运行时无需联网。
