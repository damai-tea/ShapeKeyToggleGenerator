# VRC ShapeKey Toggle Generator（形态键开关动画生成器）

> Unity 编辑器扩展，为 VRChat Avatar 批量生成形态键（BlendShape）的开关动画与多 Layer Animator Controller，用 Int 参数切换表情、配件显隐等一键开关。

## 功能特性

- **一形态键一 Layer**：自动生成 On / Off 两段动画和独立 Layer，Off 为默认状态
- **Int 参数驱动**：Equals 打开（权重锁 100）/ NotEqual 关闭（权重锁 0），瞬时切换、不带渐变
- **配置可存可导**：形态键、参数名、数值、文件前缀导出为 JSON；换工程、换网格时按形态键名字自动匹配索引恢复
- **FX 挂载**：优先通过 Modular Avatar Merge Animator 以 Append 方式合并进 FX，不覆盖现有控制器；未安装 MA 时回退写入 Descriptor 的 FX 槽
- **自动注册参数**：把控制器用到的 Int 参数补进 Descriptor 的 Expression Parameters，避免“有按钮但点了没反应”
- **Controller 复用**：已有 Controller 就地清空重建，保留 GUID，已经挂好的 FX 引用不会变成 Missing
- **Gesture Mask 修复**：一键给 Gesture 层控制器首层补 SDK 自带的 vrc_HandsOnly Mask
- **曲线自检**：生成后回读校验空片段，Console 打印「参数 = 数值 → 形态键」对照表

## 环境要求

- Unity 2022.3.22f1
- VRChat Avatars SDK 3.10.6（或相近版本）
- 可选：Modular Avatar / NDMF

## 安装

1. 将 `ShapeKeyToggleGenerator1.cs` 放入项目 `Assets` 目录下任意名为 `Editor` 的文件夹（如 `Assets/Editor/`）；
2. Unity 菜单 `Tools > 形态键开关动画生成器` 打开窗口。

## 使用步骤

1. **步骤 1**：选择 Avatar 层级内的目标 GameObject（根物体、子物体、网格物体均可）；
2. **步骤 2**：点「+ 添加形态键行」，选择形态键，填写参数名（留空默认 `fase`）、数值（1 起步，范围 0～255）、文件前缀；
3. **可选**：用「导出配置… / 导入配置…」存取 JSON 配置；
4. **步骤 3**：确认 Controller 文件名、输出文件夹、是否挂载到 FX；
5. 点「生成动画 + 多 Layer Animator Controller」；
6. 按 Console 打印的对照表，在 Expression Menu 里填写对应数值；
7. 构建若报 “Gesture Layer needs valid mask on first animator layer”，点「修复 Gesture 层 Mask」补首层 HandsOnly。

## 限制与注意

- 一次只处理当前选中的一个 SkinnedMeshRenderer；身体、衣服、头发等多个网格需要分别生成或手动合并；
- 一形态键一 Layer，形态键数量多时状态机评估开销线性增长，注意 Quest / 移动端性能；
- 每层 writeDefaultValues 开启，进入状态时会把对应形态键重置为 0；模型原有非 0 预设值会被清零，这是当前设计取舍；
- 参数类型固定 Int，不支持 Float / Bool / Trigger；
- 建议先在空工程或备份工程测试，不要直接对现成 Avatar 开启自动挂载；
- 生成过程不支持 Ctrl+Z，操作前请先备份工程。

## 截图 / 演示

> 待补充：生成结果与参数切换演示（GIF / 演示视频见 B 站简介）。

## 反馈

Issue 或私聊反馈均可。作者平时上学不常在线，反馈会集中在周末或假期整理修复，改完后更新版本。

## 许可证

[MIT License](LICENSE)，可自由使用、修改与分发，需保留版权声明。
