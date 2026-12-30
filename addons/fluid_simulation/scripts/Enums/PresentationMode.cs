namespace FluidSimulation;

/// <summary>
///     流体呈现模式枚举
///     决定模拟结果如何被绘制到输出纹理。
/// </summary>
public enum PresentationMode
{
    /// <summary>现有 2D 显示：直接显示染料，可选 WFS 法线着色。</summary>
    Legacy,

    /// <summary>2.5D 体积呈现：把 2D 染料解释为有厚度的体积，进行步进着色。</summary>
    Volume25D
}
