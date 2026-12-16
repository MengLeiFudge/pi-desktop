# PiDesk

PiDesk 是 Windows 下的**多工作区、多 Pi 会话桌面工作台**：它把多路原生 Windows Terminal（WT）中的 Pi 会话收拢到一个桌面窗口内统一看管和切换，同时通过 MCP / CLI 桥接层让 Antigravity 等编排端并发调度多个后台 Pi 会话干活，用户可随时在同一界面查看、切换或接管。

## 设计原则与边界

- **不越权终止未托管 Pi**：周期扫描只做状态观测，绝不在后台静默强杀未嵌入当前窗口的 Pi（它可能在外部终端运行或处于编排待命状态）。只有在用户显式接管同一会话并确认后，才向目标 Pi 发送带身份核验（PID、启动标识、会话路径与截止时间）的退出指令。
- **不改写原始 `.jsonl` 会话文件**：归档仅记录在 `%LOCALAPPDATA%\PiDesk\archived-sessions.json`（纯元数据软归档，收到新消息自动恢复），绝不挪动或改写 `~/.pi/agent/sessions/**/*.jsonl`，保证原生 `pi /resume` 始终完整可见。
- **保持原生终端与输入体验**：直接使用 Windows Terminal 渲染、配色与剪贴板，焦点恢复直达 WT 内部 `InputSite` 以保障中文 IME 稳定工作；切换已有会话时采用容器置顶再隐藏旧容器的方式避免闪屏；MCP 后台创建会话（`activate=false`）不抢占前台窗口。
- **面向数千会话的低开销设计**：侧栏采用扁平虚拟化列表与按需 UIA 节点；会话目录以 `FileSystemWatcher` 变更驱动并低频兜底，避免空闲轮询卡顿或高 CPU 占用。

## 目录结构

```text
pi-desktop/
├── src/            # WPF 桌面端源码（窗口、终端宿主、会话索引、批量归档/删除、迁移）
├── bridge/         # MCP 服务器、CLI 控制端与 Pi 终端状态扩展（发布时平铺至 out/）
├── integrations/   # Antigravity (AGY) MCP 配置模板与多会话编排技能
├── scripts/        # 构建重开与 Pi 一键更新引导脚本
├── resources/      # 应用图标与 Windows 清单
├── PiDesk.csproj   # .NET 10 WPF 项目文件
├── rebuild.cmd     # 一键编译发布并重开入口
└── LICENSE         # MIT License
```

## 使用

- 安装 Windows Terminal 与 Windows Pi 后，运行 `rebuild.cmd` 即可编译发布到 `out\PiDesk.exe` 并自动启动。
- Windows Terminal 需启用 `wt.exe` 执行别名，并开启「在标题栏显示终端标题」。
- 右侧终端直接使用 Windows Terminal 原生渲染、配色、中文输入法与剪贴板（纯截图用 Pi 的 `Alt+V`）。
- 在「更多操作 → 设置」里预览并调整侧栏和标题字号（12–20，默认 14）。在终端里按住 `Ctrl` 滚动鼠标滚轮可缩放当前终端，`Ctrl+0` 恢复默认字号。新终端的默认字号由 Windows Terminal 配置文件中的「外观」设置决定。
- 侧栏支持搜索过滤、工作区拖拽排序、`已归档` 视图一键切换（纯软归档，不挪动 `.jsonl`，收到新消息自动恢复），以及菜单中的「批量归档/删除会话」。
- 在侧栏会话行上关闭终端，或右键打开会话菜单重启终端。顶栏「更多操作」中可以更新 Pi、导出或导入配置。

## ConPTY 预览版（Windows x64）

预览版沿用 WPF 侧栏，右侧用 WebView2 和 xterm.js 显示选中的终端。独立的 Node.js 进程托管 ConPTY，后台会话各自保留屏幕和最多 1000 行滚动记录。点击窗口的关闭按钮后，终端继续运行。再次打开预览版即可接回。要结束所有预览版终端，请选「更多操作 → 退出并关闭全部终端」。系统重启或后台进程退出后，未保存的终端内容会丢失。

在安装了 .NET 10 SDK、WebView2 Runtime、Node.js x64 和 Pi 的机器上，从仓库根目录执行以下命令。

```powershell
npm ci --prefix preview --ignore-scripts
dotnet publish PiDesk.csproj -c Release -p:ConPtyPreview=true -o dist/PiDesk-Preview
.\dist\PiDesk-Preview\PiDesk.Preview.exe
```

- 预览版和 WT 版可同时运行。两者共用 Pi 会话文件、归档信息和终端状态，窗口设置、索引和控制命令分开保存。预览版的窗口设置和后台连接密钥位于 `%LOCALAPPDATA%\PiDeskPreview`。
- 点击标有「外部」的会话可只读查看最近对话。只读取文件末尾 4 MiB 中最多 100 条已保存的用户和助手文字，不显示原终端的实时画面。
- 预览版终端默认使用 Cascadia Mono、12 磅和 Campbell 配色。在「更多操作 → 设置」里调整所有预览终端的字号，也可用 `Ctrl + 滚轮` 缩放，`Ctrl+0` 复位。
- 要让 AGY 在预览版创建会话，使用 `dist\PiDesk-Preview\pidesk-mcp.mjs`。原先的 `out\pidesk-mcp.mjs` 仍向 WT 版发送面板命令。

## 构建与发布

- 只有从源码目录下的 `out\PiDesk.exe` 启动时，「更多操作」才显示「编译并重开」和「导出 EXE…」。前者与根目录的 [`rebuild.cmd`](rebuild.cmd) 都调用 [`scripts/rebuild.ps1`](scripts/rebuild.ps1)。
- 脚本会在 `obj\rebuild\` 暂存发布，成功后原子替换 `out\` 并重开新版，同时自动恢复正在运行的会话终端；构建日志位于 `%LOCALAPPDATA%\PiDesk\rebuild\build.log`。

## MCP / CLI 与 Antigravity (AGY) 集成

- MCP 服务入口：`out\pidesk-mcp.mjs`
- CLI 工具：`node out\pidesk-ctl.mjs <command> --json`
- Antigravity 配套模板位于 [`integrations/antigravity/`](integrations/antigravity/)：
  1. 参考 [`mcp_config.example.json`](integrations/antigravity/mcp_config.example.json) 将 `pidesk` 注册到 `~/.gemini/config/mcp_config.json`（将 `<PIDESK_DIR>` 替换为本机路径）。
  2. 将 [`skills/pidesk-orchestrator/SKILL.md`](integrations/antigravity/skills/pidesk-orchestrator/SKILL.md) 复制到 `~/.gemini/config/skills/pidesk-orchestrator/SKILL.md`（同步替换 `<PIDESK_DIR>`），即可启用 AGY 并行多会话 Pi 编排。

## License

本项目采用 [MIT License](LICENSE) 开源协议。
