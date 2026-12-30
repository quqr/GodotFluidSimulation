# fluid-simulation - 2D 流体模拟插件

基于 Godot 4.6 的实时 2D 流体模拟插件，使用 GPU Compute Shader 实现流体效果。

https://github.com/user-attachments/assets/a6270cdd-6036-4ba4-8051-58c2f97aa230

## 特性

- **GPU 加速计算** - 基于 Navier-Stokes 方程，所有计算在 GPU 上并行执行
- **多种发射器** - 支持流体发射器（FluidEmitter）和力发射器（FluidForceEmitter），含点/圆/矩形/线段/纹理遮罩五种发射形状
- **障碍物交互** - 流体与刚体、角色控制器等物理对象实时交互
- **高度可配置** - 分辨率、衰减、涡度增强、压力迭代等参数均可调节
- **2.5D 体积呈现** - 可将 2D 染料解释为有厚度的体积进行步进着色（吸收、透射、方向光、可选自阴影、噪声侵蚀与步进抖动），并可随时切回原有 2D 显示
- **贴地交互雾（GroundFog）** - 独立的 3D 场景模块：世界 XZ 浅水模拟（MAC 面速度、涡度约束、连续 curl-noise 湍流）+ 高对比平流染料场 + 屏幕空间体积步进（逐段高度感知散射、HG 相函数、自阴影、IGN 抖动、深度软相交）；支持移动物体自动推雾/犁沟/堤岸/涡旋、挥砍/回旋踢/跳跃/炮弹/爆炸、障碍阻挡与点光遮挡、`Area3D` 无雾区、地形高度图与雾域跟随目标；带参数控制面板（滑块/取色器/预设）与综合地形测试地图
- **跟随系统** - 流体域可跟随摄像机或任意节点移动，支持无限流体效果

### 核心节点

| 节点                  | 说明                     |
| ------------------- | ---------------------- |
| `FluidSimulation2D` | 流体模拟主节点，管理 GPU 资源和渲染管线 |
| `FluidEmitter`      | 流体发射器，向流体中注入颜色和速度      |
| `FluidForceEmitter` | 力发射器，向流体施加方向性外力        |
| `FluidObstacle2D`   | 障碍物组件，使流体与物理对象交互       |

## 示例场景

### WorldFluidTest

**路径**: `Scenes/world_fluid_test.tscn`

演示完整的流体模拟流程：

- 鼠标绘制流体交互
- 摄像机跟随流体域
- 障碍物自动检测和绘制
- 按 `V` 在 2.5D 体积呈现（`Volume25D`）与原有 2D 显示（`Legacy`）之间切换

### Fluid25D3DTest

**路径**: `Scenes/fluid25d_3d_test.tscn`

将现有 2.5D 呈现放进真正的 Godot 3D 场景做观感测试，**不包含 3D 网格流体求解器**：

- 底层仍是 `FluidSimulation2D` 的 2D 模拟与 `Volume25D` 体积输出，经透明 `SubViewport` 贴到 3D 卡片/多层切片上
- 3D 透视相机、网格地面、柱子、方向光阴影提供空间参照
- 鼠标拖动环绕、滚轮缩放、`1` 单卡片、`2` 多层切片、`L` 切换、`Space` 随机爆发、`P` 暂停

### GroundFogTest

**路径**: `Scenes/ground_fog_test.tscn`

《塞尔达传说：时之笛》重制版风格的地面雾测试场景，使用独立的 `addons/ground_fog` 模块（不改动 2D 流体插件）：

- 夜间场地、三根柱子和两个箱子（`ground_fog_obstacles`，阻挡雾流）、一盏闪烁的灯笼点光、自动沿李萨如轨迹移动并跳跃/挥砍/回旋踢的胶囊（`ground_fog_bodies`，自动推雾、涡旋、起跳聚雾、落地扬雾），以及定时开炮的炮台（炮口锥形、炮弹细通道、落点爆炸）
- 综合地形测试地图（始终开启）：运行时程序化生成 `512×512` 高度图 + `128×128` `ArrayMesh` 地形网格，32×32m 内七个分区——中心噪声丘陵交互区、西缓坡、西北台地陡崖、北双峰山脊鞍部、东北角 1.5m 压力陡崖、东 4 级梯田、南碗形盆地（基准地面 0.8m，单一高度比例尺 1.5m）；所有障碍/炮台/灯笼/无雾区/Runner/炮弹按地形高度落地，鼠标推雾改为与地形求交
- 鼠标拖动环绕、滚轮缩放、`Space`/右键在鼠标处推雾、`E` 中心爆炸、`F` 开炮、`R` 重置、`P` 暂停、`Tab` 参数面板；数字键 `0..7` 或 CLI `--view=N`（`--` 之后）切换视角预设：`0` 全景俯视、`1` 中心交互区（默认）、`2..7` 六个地形分区，便于逐区录制对比

## 文档

完整的参数说明与使用指南见 [addons/fluid\_simulation/docs/使用说明.md](addons/fluid_simulation/docs/使用说明.md)，涵盖：

- `FluidSimulation2D` / `FluidEmitter` / `FluidForceEmitter` 全部导出参数详解
- 五种枚举类型参考（`EmissionShape` / `EmissionMode` / `VelocityPattern` / `ForcePattern` / `RangeSampleMode`）
- 坐标系统说明（世界坐标 / 流体 UV / 流体像素）
- 17 步渲染管线流程与参数对应关系
- 7 个常见用法示例（鼠标绘制 / 烟雾 / 爆炸 / 风力 / 旋涡 / 引力井 / 跟随摄像机）

## 参考

- [WebGL-Fluid-Simulation](https://github.com/PavelDoGreat/WebGL-Fluid-Simulation)
- [godot-fluid-simulation](https://github.com/Jules5/godot-fluid-simulation)
- [让流体模拟融入你的2D游戏中\~光影\~碰撞\~无限距离\~](https://www.bilibili.com/video/BV1RPb8zAEzY)
