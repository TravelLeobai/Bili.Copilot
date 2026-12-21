using ComputeSharp;
using ComputeSharp.D2D1;

namespace RifeWinMlBench;

/// <summary>
/// RIFE 1080p full-resolution warp + occlusion mask blend shader (ComputeSharp.D2D1).
/// Inputs:
///   0: Frame0 (1920x1080 BGRA8)
///   1: Frame1 (1920x1080 BGRA8)
///   2: Optical Flow (736x1280 RGBA float: xy = flow0, zw = flow1)
///   3: Occlusion Mask (736x1280 R float)
/// </summary>
[D2DInputCount(4)]
[D2DInputComplex(0)]
[D2DInputComplex(1)]
[D2DInputComplex(2)]
[D2DInputComplex(3)]
[D2DInputDescription(0, D2D1Filter.MinMagMipLinear)]
[D2DInputDescription(1, D2D1Filter.MinMagMipLinear)]
[D2DInputDescription(2, D2D1Filter.MinMagMipLinear)]
[D2DInputDescription(3, D2D1Filter.MinMagMipLinear)]
[D2DRequiresScenePosition]
[D2DShaderProfile(D2D1ShaderProfile.PixelShader40)]
[D2DGeneratedPixelShaderDescriptor]
public readonly partial struct RifeWarpBlendShader : ID2D1PixelShader
{
    private readonly float _flowScaleX;
    private readonly float _flowScaleY;
    private readonly float _invScaleX;
    private readonly float _invScaleY;

    public RifeWarpBlendShader(float flowScaleX, float flowScaleY, float invScaleX, float invScaleY)
    {
        _flowScaleX = flowScaleX;
        _flowScaleY = flowScaleY;
        _invScaleX = invScaleX;
        _invScaleY = invScaleY;
    }

    public float4 Execute()
    {
        float2 pos = D2D.GetScenePosition().XY;
        float2 flowPos = new float2(pos.X * _invScaleX, pos.Y * _invScaleY);

        float4 flow = D2D.SampleInputAtPosition(2, flowPos);
        float mask = Hlsl.Saturate(D2D.SampleInputAtPosition(3, flowPos).X);

        float2 pos0 = pos + new float2(flow.X * _flowScaleX, flow.Y * _flowScaleY);
        float2 pos1 = pos + new float2(flow.Z * _flowScaleX, flow.W * _flowScaleY);

        float4 c0 = D2D.SampleInputAtPosition(0, pos0);
        float4 c1 = D2D.SampleInputAtPosition(1, pos1);

        return Hlsl.Lerp(c1, c0, mask);
    }
}
