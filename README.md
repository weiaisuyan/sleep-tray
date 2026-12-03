# sleep-tray 睡眠托盘工具（笔记本专用）

无窗口托盘应用：左键单选取「插电后多久睡眠」，右键管开机自启与退出。

## 功能

- **左键单击托盘图标**：弹出单选菜单，设置「插电（AC）下多久后睡眠」：从不 / 15 分钟 / 30 分钟 / 1 小时 / 2 小时 / 3 小时 / 5 小时。菜单顶部灰字显示当前 AC/DC 值（电池值只读，程序不修改）。
- **右键单击**：开机自动启动开关 / 打开 Windows 电源设置 / 退出。
- **开机自启机制**：勾选 = 创建计划任务 `\SleepTrayPower`（登录时触发、最高权限、电池供电也可启动、无执行时限）；取消 = 删除该任务，下次登录程序彻底不出现。

## 实现原理

- 托盘为自绘 `Shell_NotifyIcon` 隐藏窗口（非 WinForms NotifyIcon）。程序以管理员运行，Windows 的 UIPI 会拦截 explorer（普通权限）发来的 `WM_USER` 消息导致点击无响应；程序对托盘消息调用 `ChangeWindowMessageFilterEx` 放行，左右键点击才能正常触发。

- 走 Windows 官方 `powercfg` 接口（Win32 `PowerWriteACValueIndex` 的命令行封装），修改当前电源方案的 `SUB_SLEEP\STANDBYIDLE` 的 **AC** 值，与「设置 > 系统 > 电源和电池」显示的是同一个值。
- 电池（DC）值只读显示，永不修改。
- 修改后调用 `/setactive SCHEME_CURRENT` 立即生效。
- 启动时若非管理员会自动提权重启（首次 UAC 一次），之后由计划任务以最高权限拉起，全程零弹窗。

## 构建

```bat
build.cmd
```

输出 `sleep-tray.exe`（依赖 .NET Framework 4.x，Win10/11 系统自带，无需 SDK）。

## 部署位置

笔记本 `D:\程序\睡眠管理\`（只放 exe 运行副本），桌面快捷方式「睡眠托盘」。

源码在项目目录 `E:\AI\项目\睡眠管理`（台式机）/ 克隆自本仓库；开发与运行分离。

## 验证

`sleep-tray.exe -check`（无 UI 自检，输出当前被管状态，管理员下还会写回同值验证权限通道）。