# 扩展源码仓库约定 v1

官方和第三方扩展都以独立 Git 源码仓库分发。仓库必须包含可编辑源码、构建配置、依赖锁定文件和构建说明。构建产物留在本机。配置页的「从 Git 安装」拉取默认分支，按仓库类型运行构建命令。

安装目录就是工作目录。预设位于 EXE 旁 `presets/<id>/`，插件位于 `plugins/<id>/`，也可分别通过 `--presets-dir`、`--plugins-dir` 指定。Core 宿主与 `extensions:check` 均同时支持目录名为完整 `id`（`<author>.<name>`）或开发短名（`<name>`），自定义修改直接在该仓库中完成。从旧短 ID 升级到命名空间 ID 时，可在清单声明 `"legacyId"` 让 Core 启动或导入升级时自动迁移已有设置。构建产物留在工作目录，加入 `.gitignore`。

## 预设

```text
latenite/
  preset.json           # formatVersion=1、浏览器 sdkVersion=2、版本、场景及插件依赖
  plugins.txt           # 每行一个插件 Git 仓库地址
  defaults.json         # 作者默认参数，不含用户连接凭据
  settings/             # 各场景自行提供的参数页
  sidebar.html          # 可选，预设的侧栏控件
  package.json          # 必须提供 check、build 脚本
  package-lock.json
  tsconfig.json
  vite.config.ts
  source/               # 可编辑 HTML、CSS、TS/JS 和素材
    index.html
  ui/                   # 本地构建输出，Git 忽略
```

`preset.json` 声明 `"build": {"kind":"vite","output":"ui"}`（需要 Vite 构建），或对于纯静态免构建预设声明 `"build": {"kind":"none"}`（直接打包并运行 `entry` 指向的静态 HTML/JS/CSS）。发行清单建议显式声明 `"author"` 并使用 `"<author>.<name>"` 完整 `id`（旧短 ID 仍向后兼容）；可选补充 `"license"`、`"preview"`（`.png`/`.webp` 封面）和 `"fonts"` 列表。

安装地址写在 `plugins.txt` 中，每行一个 Git 仓库地址。列全必需插件的仓库地址，也可以列入希望一起安装的可选插件。没有依赖时提交空文件。Core 会忽略空行。插件 ID、最低版本、是否必需及可选的预编译 `packageUrl` / `sha256` 由 `preset.json` 的 `plugins` 声明。

构建命令（`build.kind = "vite"`）：`npm ci`、`npm run build`；免构建预设（`build.kind = "none"`）无需前端构建步骤。仅修改 `settings.html`、默认参数或清单时不必编译前端；修改 source 后必须重新构建并刷新预览/OBS，清单结构变更后刷新列表并重新应用预设。

## 原生插件

```text
when.desktop-audio/
  plugin.json           # sdkVersion=1、author、完整 id、版本、入口程序集、类型、能力和 files
  DesktopAudio.csproj   # 仅引用独立 Contracts SDK
  *.cs                 # 可编辑插件源码，也可放入源码子目录
  build.ps1            # 接受 -SdkPath，校验 SDK major
  NuGet.Config
  settings.html        # 可选，由插件自行定义配置项
  DesktopAudio.dll     # 本地构建输出，Git 忽略
  DesktopAudio.deps.json
```

`plugin.json` 声明 `"build": {"kind":"dotnet","project":"DesktopAudio.csproj","sdkVersion":1}`，建议同时声明 `"author"`、`"license"` 与 `"sdkVersion": 1`；源码仓库本地目录名可使用短名或完整 `<author>.<name>`（Core 安装后统一位于 `plugins/<id>/`）。若有第三方 NuGet 依赖，须确保 `build.ps1` 将其运行时 DLL 复制到 `plugin.json` 旁（`pack-plugin.ps1` 会自动收集 `.deps.json` 中引用且存在于插件目录的运行 DLL，并排除共享的 `StreamUI.Contracts.dll`）；若运行期还依赖额外的脚本或资源文件（如 `MediaSession.ps1`），应在 `"files": ["MediaSession.ps1"]` 中列出相对路径以便打入 `.suiplugin` 发行包。保留插件依赖的资源和脚本源码；不得引用 Core 源码或依赖其源码目录结构。有额外 NuGet 包时须提交锁定文件并说明还原方式。

构建命令：`powershell.exe -NoProfile -File build.ps1 -SdkPath <SDK目录>`。输出的程序集和依赖描述放在清单声明的位置。更新前先停用使用它的预设/插件，退出 Core，再更新源码和构建，最后启动 Core。Core 直接加载安装目录，不再复制一个用户目录副本。

旧版留在用户数据目录 `plugins/` 的文件不会删除。若该目录里有独有插件或自定义源码，手动迁到安装目录，或用 `--plugins-dir` 指向原目录；原有 plugin-settings、plugin-data 仍保存在用户数据目录。

## 配置页与验证

Core 只承载配置面板和保存接口。标题、OBS 绑定、暂离等具体字段属于预设场景；连接参数属于能力插件，各自由 settingsPage 提供。预设可用 sidebarPage 提供侧栏预览控件。Core 没有 OBS、弹幕或暂离业务字段。

参数项应自动保存。文本输入合并约 300 ms 的连续修改，开关和选择项立即提交；只 PATCH 改动字段，不能把读取到的整份合并设置作为单个字段的保存内容。SDK 的 `createAutoSave` 提供写入排队及失败保留，见 API.md。作者默认值和用户覆盖分开；Git 更新不会重写用户配置。

在 Core 中运行：

```powershell
npm run extensions:check -- plugins/desktop-audio plugins/system-media presets/latenite
```

检查以 Git 跟踪列表为准：源码与构建配置必须被跟踪，DLL、EXE、bin、obj、ui（仅 `build.kind = "vite"` 时）、node_modules、release 不得被跟踪。校验不会执行扩展代码，也不替代构建及运行测试。仓库中的 README 必须说明 SDK/工具链要求、构建命令、配置项和更新步骤。

## 打包为发行包

在 Core 仓库根目录可执行以下通用打包脚本（输出文件遵循 `<author>.<name>.(suipreset|suiplugin|suipack)` 命名规范）：

```powershell
npm run pack:preset -- presets/latenite --out release
npm run pack:plugin -- -PluginDir plugins/obs-scenes -OutDir release
npm run pack:bundle -- -Author when -Name starter -DisplayName "StreamUI Starter" -Version 1.0.0 -Packages release/when.obs-scenes.suiplugin -OutDir release
```
