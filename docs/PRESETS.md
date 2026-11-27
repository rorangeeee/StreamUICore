# 外置预设格式 v1 / 浏览器 SDK 2

预设既可以通过源码仓库（在 Core 配置页使用「从 Git 安装」），也可以打成标准发行包（`.suipreset` / `.suipack`）分发。从 Git 安装时构建结果保存在 `presets/<id>/`；仓库根目录必须包含 `plugins.txt`，每行填写一个插件的 Git 仓库地址，没有插件依赖时提交空文件。

~~~json
{
  "formatVersion": 1,
  "sdkVersion": 2,
  "id": "when.latenite",
  "author": "when",
  "name": "我的直播间",
  "version": "1.0.0",
  "license": "MIT",
  "preview": "preview.png",
  "fonts": ["Hexin Pixel"],
  "defaultScene": "live",
  "defaults": "defaults.json",
  "sidebarPage": "sidebar.html",
  "scenes": [
    {"id":"live","name":"直播","entry":"ui/index.html","settingsPage":"settings/live.html","defaults":"defaults/live.json","width":1920,"height":1080,"view":"live","runtimeGroup":"overlay"},
    {"id":"pause","name":"覆盖层配置","role":"overlay","entry":"ui/index.html","settingsPage":"settings/pause.html","defaults":"defaults/pause.json","width":1920,"height":1080,"view":"pause","runtimeGroup":"overlay"}
  ],
  "plugins": [
    {"id":"when.obs-scenes","minimumVersion":"1.0.1","required":true,"packageUrl":"https://example.com/when.obs-scenes.suiplugin","sha256":"..."}
  ],
  "build": {"kind":"vite","output":"ui"}
}
~~~

目录名优先使用完整清单 `id`；为了兼容源码开发目录，Core 也接受目录名为短名（即 `id == "<author>.<目录名>"`）。新规范及公开发行包统一使用 `<author>.<name>` 命名空间（`author` 与 `name` 均使用 1–30 位小写字母、数字和短横线；带命名空间的 `id` 必须同时显式声明匹配的 `author`），同时向后兼容旧版无命名空间的短 ID（`demo` 等）；若从旧版短 ID 升级到命名空间 ID，可在清单中声明 `"legacyId": "<旧短ID>"`，Core 启动或升级包时会自动迁移 `core-settings.json`、`preset-settings` 与 `scene-settings`。UI 侧优先展示 `name`，显示技术 ID 时可剥离 `author.` 前缀。局部场景 ID 与 `runtimeGroup` 仍使用 1–30 位小写字母、数字和横线，全局场景 ID 为 `<preset-id>__<scene-id>`。所有资源必须是仓库内的相对路径，不允许绝对路径、URL、`..` 或符号链接。`settingsPage`、`defaults`、`sidebarPage`、`preview`、`fonts`、`license`、`legacyId` 可省略；声明的文件必须存在。

- `preview`：可选封面图相对路径，支持 `.png` 或 `.webp`。
- `fonts`：可选字体名称数组（最多 32 项），供配置页与诊断提示检查本机字体是否可用。
- `build.kind`：支持 `"vite"`（从源码构建输出至 `build.output`，如 `"ui"`）或 `"none"`（纯静态免构建预设，直接分发 `entry` 等静态资源）。

## 三层发行包规范

公开发布的扩展包统一遵循 `<author>.<name>.<后缀>` 强制命名规则（`<author>` 与 `<name>` 均为小写字母、数字与短横线，版本号留在清单 `version` 字段，方便同名覆盖升级）：

1. **预设包 `<author>.<name>.suipreset`**：纯静态 Web 资源（`preset.json`、`ui/` 或静态 `entry`、`defaults*`、`settings/`、`preview`、可选 `source/`），**严禁包含任何原生可执行、快捷方式或脚本文件**（`.dll`、`.exe`、`.ps1`、`.psm1`、`.psd1`、`.ps1xml`、`.bat`、`.cmd`、`.vbs`、`.vbe`、`.jse`、`.com`、`.msi`、`.msp`、`.msix`、`.appx`、`.scr`、`.pif`、`.lnk`、`.url`、`.reg`、`.hta`、`.wsf`、`.wsh`、`.msc`、`.scf`、`.inf`、`.cab`、`.jar`、`.sys`、`.ocx`、`.cpl`、`.node`、`.so`、`.dylib`）。
2. **单插件包 `<author>.<name>.suiplugin`**：预编译原生插件（`plugin.json`、入口 `.dll` / `.deps.json`、依赖 DLL、可选 `settings.html` 及 `files` 中声明的运行时附件如 `.ps1`）。
3. **组合包容器 `<author>.<name>.suipack`**：容器型 ZIP，根目录包含 `pack.json`（描述包名、作者、版本与条目清单）以及若干标准 `<author>.<name>.suiplugin` / `<author>.<name>.suipreset` 子包文件：

~~~json
{
  "formatVersion": 1,
  "id": "when.starter",
  "author": "when",
  "name": "StreamUI Starter 插件包",
  "version": "1.0.0",
  "description": "常用通用能力插件组合",
  "license": "MIT",
  "entries": [
    {
      "kind": "plugin",
      "file": "when.obs-scenes.suiplugin",
      "id": "when.obs-scenes",
      "name": "OBS 场景联动",
      "version": "1.0.1",
      "sha256": "...",
      "selectedByDefault": true
    }
  ]
}
~~~

## 场景参数与快捷控制

每个场景通过自己的 defaults 定义作者参数，由 settingsPage 提供配置页面。用户覆盖保存在 scene-settings/<global-id>.json。根 defaults 和 settingsPage 可用于跨场景共享参数，与场景 scope 分开。

Core 不定义标题、颜色、OBS 场景名或暂离字段。参数页使用 getSceneContext().sceneId 读取该场景设置，并 PATCH 具体改动。保存只保留与当前作者默认值不同的覆盖，避免一个标题修改固定其余默认布局。

view 是预设作者的标记，Core 不解释它。role 默认为 scene，表示可播放主场景；role:overlay 保留独立配置和默认值，不可通过 selectScene 替换主场景。覆盖画面由预设运行页自行组合，Core 不另建覆盖 iframe。默认场景必须为主场景。

预设可用 sidebarPage 提供 Host 控件。LATENITE 的暂离开关更新共享预设参数 controls.away，实际输出和预览同步响应，不改变各自的主场景与播放时钟；暂离表现属于预设，Core 没有 awayScene 或暂离专用 API。

Core 0.6.1 起，预设还可在根清单声明托盘右键菜单开关：

~~~json
"trayControls": [
  { "label": "显示遮罩", "setting": "controls.cover" }
]
~~~

label 是菜单文字，setting 是共享预设参数的点分路径；该路径必须在 defaults 中声明为布尔值。最多 16 项，路径不能重复，不支持数组索引或执行脚本。Core 读取当前值作为勾选状态，点击时仅 PATCH 对应字段，并广播 preset.settingsChanged。网页控件和托盘因此共用保存与同步机制，点击不会选择场景或生成播放时钟。

菜单仅显示当前启用预设的声明。停用或切换预设会移除旧入口；已更换预设的过期菜单操作会被拒绝。参数类型无效时开关置灰。Core 只处理通用布尔参数，具体开关含义与画面效果由预设实现。

## 能力组件

plugins 声明启用时检查的插件 ID、最低版本、必需状态，以及可选的预编译 `.suiplugin` 下载地址与校验和，例如

~~~json
{
  "id": "when.obs-scenes",
  "minimumVersion": "1.0.1",
  "required": true,
  "packageUrl": "https://example.com/when.obs-scenes.suiplugin",
  "sha256": "..."
}
~~~

`packageUrl` 必须为 `https://` 地址（本地调试允许 `http://127.0.0.1` / `http://localhost`）。在 `plugins.txt` 中列出必需插件的 Git 仓库地址；Core 从 Git 安装时读取该文件，启用预设时检查版本并启动必需插件。OBS 插件提供连接和事件。LATENITE 在各场景参数中声明 `obsSceneName`，其组件监听 `plugin.when.obs-scenes.scene-changed`；只有非空且匹配的场景才切换并播放动效。未匹配的事件不改变输出，也不播放动效。预览组件不执行实际 OBS 联动。

其他组件按需订阅 laplace、desktop-audio、system-media 数据。连接参数保存在插件 scope，视觉与业务逻辑不进入 Core。

## 常驻运行与动画

相同 runtimeGroup、entry 和画布尺寸的视图复用 iframe，通过 scene.leave / scene.enter 更新上下文，保留弹幕历史与动画时钟。scene.playback 包含通用 id、startedAt、animate，预设自行绘制连续动效。

普通场景可指定 transition 模块，导出 play({container,from,to,covered,signal})。动画遮住画面后调用 covered()，完成时返回，取消时释放动画；最长 15 秒。

透明输出根页面使用 color-scheme:normal，并显式设置 html,body 背景透明。深色配色只用于配置面板或局部控件。

## 更新

源码仓库结构见 REPOSITORIES.md。在安装仓库中修改、构建；修改清单后刷新并重新应用，修改源码后构建并刷新预览和 OBS。用户参数与作者文件分开。

Core 0.5 使用浏览器 SDK 2。旧预设不能再依赖 Core 的 obs、chat、away 字段，需改为自己的能力组件与场景实现。
