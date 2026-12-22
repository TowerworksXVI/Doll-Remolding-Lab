using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Remold.Core.Project;

namespace Remold.Core.Migoto;

/// <summary>The warning a mod that only works with the game's GPU skinning on shows in game while it is off,
/// in the style of a loader's own warnings but at the top middle, clear of those. With GPU skinning off, a
/// replaced part's draws bind the posed buffer the game fills on the processor, whose hash is known from its
/// size; the first such draw starts the warning, which stays up for as long as a loader's does and comes back
/// at the next load. Only an indexed draw counts: a face's skinning pass reads a buffer of the same hash, and
/// an index buffer left bound from an earlier draw would match there with GPU skinning on. Its sections use
/// only syntax every supported loader reads. Mods showing one at once stack theirs: an ini parameter every mod
/// shares holds the height drawn so far in the frame.</summary>
internal static class GpuSkinningNotice
{
    internal const string ImageFile = "gpu_skinning_notice.dds";
    internal const string ShaderFile = "gpu_skinning_notice.hlsl";
    internal const string Needed = "zz_gpu_skinning_off";
    internal const string Until = "zz_notice_until";
    const int Seconds = 10, MaxWidth = 1000, Gap = 5, Row = 113;
    const string Section = "CustomShaderGpuSkinningNotice";

    internal static readonly string[] Variables = { Needed, Until };

    internal static IEnumerable<string> PresentLines(string? modKey)
    {
        yield return $"if ${Needed}" + (modKey is null ? "" : $" && ${ModKeys.VariableFor(modKey)} == 0");
        yield return $"if ${Until} == 0";
        yield return $"${Until} = time + {Seconds}";
        yield return "endif";
        yield return $"if time < ${Until}";
        yield return $"run = {Section}";
        yield return "endif";
        yield return "endif";
        yield return $"post x{Row} = 0";
    }

    internal static string TextFor(string modName) =>
        $"WARNING: {string.Join(' ', modName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))} "
        + "requires GPU skinning to be enabled through your mod loader";

    /// <param name="draws">each replaced draw's key, with the slot-0 hash it binds while GPU skinning is
    /// off</param>
    internal static string Sections(IEnumerable<(string DrawKey, string CpuPosedHash)> draws, string modName)
    {
        var b = new StringBuilder();
        int i = 0;
        foreach (string key in draws.Select(d => (DrawSelector.Parse(d.DrawKey) with { Vb0 = d.CpuPosedHash }).Key)
                     .Distinct(StringComparer.Ordinal))
            b.Append($"[TextureOverride_GpuSkinningOff_{i++}]\nhash = {key}\nmatch_priority = 0\n"
                + $"if index_count > 0\n${Needed} = 1\nendif\n\n");
        if (i == 0) return "";
        return b.Append($"[Resource_GpuSkinningNotice]\nfilename = {ImageFile}\n\n"
            + $"[{Section}]\nvs = {ShaderFile}\nps = {ShaderFile}\nhs = null\nds = null\ngs = null\n"
            + "blend = add one inv_src_alpha\ncull = none\ndepth_enable = false\ntopology = triangle_strip\n"
            + "run = BuiltInCommandListUnbindAllRenderTargets\no0 = set_viewport bb\n"
            + "ps-t100 = Resource_GpuSkinningNotice\ndraw = 4, 0\nps-t100 = null\n"
            + $"x{Row} = x{Row} + {NoticeText.Draw(TextFor(modName), MaxWidth).Height + Gap}\n\n").ToString();
    }

    internal static void WriteFiles(string directory, string modName)
    {
        var (width, height, coverage) = NoticeText.Draw(TextFor(modName), MaxWidth);
        using (var file = File.Create(Path.Combine(directory, ImageFile)))
            DdsWriter.Write(file, DdsWriter.R8_UNORM, width, height, new[] { coverage });
        File.WriteAllText(Path.Combine(directory, ShaderFile), Shader.Replace("\r\n", "\n"));
    }

    static readonly string Shader = @"// Draws gpu_skinning_notice.dds at the top middle of the screen: this mod needs the game's GPU skinning,
// and it is off. The image holds how much of each pixel the text covers.
Texture2D<float> text : register(t100);
Texture1D<float4> IniParams : register(t120);

#ifdef VERTEX_SHADER
void main(uint id : SV_VertexID, out float4 pos : SV_Position, out float2 across : TEXCOORD0)
{
    across = float2(id & 1, id >> 1);
    pos = float4(across.x * 2 - 1, 1 - across.y * 2, 0, 1);
}
#endif

#ifdef PIXEL_SHADER
float4 main(float4 pos : SV_Position, float2 across : TEXCOORD0) : SV_Target0
{
    int width, height;
    text.GetDimensions(width, height);
    int screen = round(1 / ddx(across.x));
    // below the warnings other mods have drawn this frame
    int2 at = int2(pos.xy) - int2(max(screen - width, 0) >> 1, IniParams[ROW].x);
    if (at.x < -3 || at.x >= width + 3 || at.y < 0 || at.y >= height) discard;
    float cover = text.Load(int3(at, 0));
    return float4(float3(1, 0.27, 0) * cover, lerp(0.75, 1, cover));
}
#endif
".Replace("ROW", Row.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
