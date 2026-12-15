using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion.Meshes;
using CUE4Parse_Conversion.Meshes.PSK;
using CUE4Parse_Conversion.Textures;
using MtExtract;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SharpGLTF.Scenes;

namespace HouseServer;

using VertexBuilder = VertexBuilder<VertexPositionNormal, VertexTexture1, VertexEmpty>;
using MeshBuilder = MeshBuilder<VertexPositionNormal, VertexTexture1, VertexEmpty>;

/// <summary>
/// Writes a building's <see cref="MeshPart"/>s as one GLB in glTF space: meters, right-handed,
/// Y-up. Unreal (cm, left-handed, Z-up) maps through <see cref="UeToGltf"/> — X stays, UE Z
/// becomes Y, UE Y becomes Z. The mirror cancels UE's opposite front-face convention, so
/// CUE4Parse's index order is kept as-is (swapping corners renders every mesh inside out).
/// Meshes are shared between instances; base-color textures are embedded as PNG.
/// </summary>
public sealed class GlbExporter(AssetSource assets, ILogger<GlbExporter> log, int maxTextureSize)
{
    private const float CmToM = 0.01f;

    /// <summary>Row-vector basis change UE → glTF.</summary>
    public static readonly Matrix4x4 UeToGltf = new(
        CmToM, 0, 0, 0,
        0, 0, CmToM, 0,
        0, CmToM, 0, 0,
        0, 0, 0, 1);

    private static readonly Matrix4x4 GltfToUe = Matrix4x4.Invert(UeToGltf, out var inv) ? inv : throw new InvalidOperationException();

    private readonly ConcurrentDictionary<string, MemoryImage?> _textures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The URI prefix the amc-backend serves externalised textures under
    /// (`GET /api/houses/textures/tex-&lt;hash&gt;.webp`, same immutable cache policy as models).</summary>
    public const string TextureUriPrefix = "/api/houses/textures/";

    /// <summary>Not thread-safe (the pak provider isn't) — callers serialize. When
    /// <paramref name="writeTexture"/> is given, the GLB's embedded PNGs are re-encoded as WebP,
    /// written out as content-addressed `tex-&lt;hash&gt;.webp` files, and referenced by URI via
    /// <c>EXT_texture_webp</c> instead of being embedded — the same texture used by many buildings
    /// is then fetched (and cached) once.</summary>
    public byte[] Export(string name, IReadOnlyList<MeshPart> parts, Action<string, byte[]>? writeTexture = null)
    {
        var scene = new SceneBuilder(name);
        var meshes = new Dictionary<string, MeshBuilder?>(StringComparer.OrdinalIgnoreCase);
        var materials = new Dictionary<string, MaterialBuilder>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in parts)
        {
            var key = part.MeshPath + "|" + string.Join(",", part.MaterialOverrides);
            if (!meshes.TryGetValue(key, out var mesh))
                meshes[key] = mesh = BuildMesh(part, materials);
            if (mesh is null) continue;

            scene.AddRigidMesh(mesh, GltfToUe * part.Transform * UeToGltf);
        }

        var glb = scene.ToGltf2().WriteGLB().ToArray();
        return writeTexture is null ? glb : ExternalizeTextures(glb, writeTexture);
    }

    /// <summary>Rewrites the GLB SharpGLTF produced so every embedded image becomes an external
    /// content-addressed WebP referenced through <c>EXT_texture_webp</c>. The image bufferViews are
    /// dropped from the binary chunk and the remaining bufferViews re-laid out. JSON chunk edits
    /// are minimal so the mesh data is byte-for-byte what SharpGLTF wrote.</summary>
    private static byte[] ExternalizeTextures(byte[] glb, Action<string, byte[]> writeTexture)
    {
        const uint GlbMagic = 0x46546C67; // "glTF"
        if (glb.Length < 20 || BitConverter.ToUInt32(glb, 0) != GlbMagic) return glb;

        var jsonLen = BitConverter.ToInt32(glb, 12);
        var binChunk = 20 + jsonLen;
        if (binChunk + 8 > glb.Length) return glb;
        var binLen = BitConverter.ToInt32(glb, binChunk);
        var bin = glb.AsSpan(binChunk + 8, binLen).ToArray();

        var root = JsonNode.Parse(glb.AsSpan(20, jsonLen))!.AsObject();
        if (root["images"] is not JsonArray images || images.Count == 0) return glb;
        if (root["bufferViews"] is not JsonArray bvs) return glb;

        var droppedBv = new HashSet<int>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in images)
        {
            if (node is not JsonObject image || image["bufferView"] is not { } bvNode) continue;
            var bvIndex = bvNode.GetValue<int>();
            if (bvs[bvIndex] is not JsonObject bv) continue;

            var offset = bv["byteOffset"]?.GetValue<int>() ?? 0;
            var length = bv["byteLength"]!.GetValue<int>();
            var webp = EncodeWebp(bin.AsSpan(offset, length));
            var hash = Convert.ToHexString(SHA256.HashData(webp)).ToLowerInvariant()[..16];
            var fileName = $"tex-{hash}.webp";
            if (emitted.Add(fileName)) writeTexture(fileName, webp);

            image.Remove("bufferView");
            image["mimeType"] = "image/webp";
            image["uri"] = TextureUriPrefix + fileName;
            droppedBv.Add(bvIndex);
        }
        if (droppedBv.Count == 0) return glb;

        if (root["textures"] is JsonArray textures)
        {
            foreach (var node in textures)
            {
                if (node is not JsonObject texture || texture["source"] is not { } sourceNode) continue;
                var source = sourceNode.GetValue<int>();
                texture.Remove("source");
                var extensions = texture["extensions"] as JsonObject ?? new JsonObject();
                if (extensions.Parent is null) texture["extensions"] = extensions;
                extensions["EXT_texture_webp"] = new JsonObject { ["source"] = JsonValue.Create(source) };
            }
        }

        var extensionsUsed = root["extensionsUsed"] as JsonArray;
        if (extensionsUsed is null)
        {
            extensionsUsed = new JsonArray();
            root["extensionsUsed"] = extensionsUsed;
        }
        if (!extensionsUsed.Any(e => (string?)e == "EXT_texture_webp"))
            extensionsUsed.Add("EXT_texture_webp");

        // Re-lay out the bufferViews: drop image views, keep everything else in order and remap.
        var remap = new int[bvs.Count];
        var newBvs = new JsonArray();
        using var ms = new MemoryStream();
        for (var i = 0; i < bvs.Count; i++)
        {
            if (bvs[i] is not JsonObject bv) { remap[i] = -1; continue; }
            if (droppedBv.Contains(i)) { remap[i] = -1; continue; }

            var copy = JsonNode.Parse(bv.ToJsonString())!.AsObject();
            var offset = copy["byteOffset"]?.GetValue<int>() ?? 0;
            var length = copy["byteLength"]!.GetValue<int>();
            while (ms.Length % 4 != 0) ms.WriteByte(0);
            var newOffset = (int)ms.Length;
            ms.Write(bin, offset, length);
            remap[i] = newBvs.Count;
            copy.Remove("byteOffset");
            if (newOffset > 0) copy["byteOffset"] = JsonValue.Create(newOffset);
            newBvs.Add(copy);
        }
        while (ms.Length % 4 != 0) ms.WriteByte(0);
        var newBin = ms.ToArray();

        if (root["accessors"] is JsonArray accessors)
        {
            foreach (var node in accessors)
            {
                if (node is JsonObject accessor && accessor["bufferView"] is { } refNode)
                {
                    var old = refNode.GetValue<int>();
                    if (old >= 0 && old < remap.Length && remap[old] >= 0)
                        accessor["bufferView"] = JsonValue.Create(remap[old]);
                }
            }
        }

        // The old JsonArray still owns its children; assign after replacing it with the new array.
        root["bufferViews"] = newBvs;
        root["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = JsonValue.Create(newBin.Length) });

        var json = Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        var padded = (json.Length + 3) & ~3;
        var total = 12 + 8 + padded + 8 + newBin.Length;
        using var outStream = new MemoryStream(total);
        using var writer = new BinaryWriter(outStream);
        writer.Write(GlbMagic);
        writer.Write(2u);
        writer.Write((uint)total);
        writer.Write((uint)padded);
        writer.Write(0x4E4F534Au); // "JSON"
        writer.Write(json);
        for (var i = json.Length; i < padded; i++) writer.Write((byte)0x20);
        writer.Write((uint)newBin.Length);
        writer.Write(0x004E4942u); // "BIN\0"
        writer.Write(newBin);
        writer.Flush();
        return outStream.ToArray();
    }

    /// <summary>Re-encodes PNG bytes as lossy WebP (libwebp VP8). WebP also supports lossless
    /// (VP8L) but these textures are photographic/atlas data where lossy q82 is 3-10× smaller at
    /// visually identical quality. With <paramref name="keepAlpha"/> false the alpha channel is
    /// dropped: WebP stores alpha losslessly, and for the opaque ground textures that plane alone
    /// costs more than the whole RGB image.</summary>
    internal static byte[] EncodeWebp(ReadOnlySpan<byte> png, int quality = 82, bool keepAlpha = true)
    {
        var bytes = png.ToArray();
        using var decoded = SKBitmap.Decode(bytes)
            ?? throw new InvalidOperationException("texture could not be decoded for WebP re-encode");
        if (!keepAlpha)
        {
            // Output an opaque bitmap: WebP stores any alpha plane losslessly, and for the opaque
            // ground textures that plane costs more than the RGB data itself. Read unpremultiplied
            // pixels (handing the RGBA bitmap to an SKCanvas composites it over black, which
            // darkens semitransparent pixels), force alpha to 255, and encode from an
            // SKAlphaType.Opaque bitmap so no alpha chunk is written.
            var w = decoded.Width;
            var h = decoded.Height;
            var unpremul = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            var rgba = new byte[w * h * 4];
            var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
            try
            {
                var pixmap = decoded.PeekPixels()
                    ?? throw new InvalidOperationException("texture could not be read for WebP re-encode");
                pixmap.ReadPixels(unpremul, handle.AddrOfPinnedObject(), unpremul.RowBytes);
            }
            finally { handle.Free(); }
            for (var i = 3; i < rgba.Length; i += 4) rgba[i] = 255;

            var opaqueInfo = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var opaque = new SKBitmap(opaqueInfo);
            Marshal.Copy(rgba, 0, opaque.GetPixels(), rgba.Length);
            using var opaqueImage = SKImage.FromBitmap(opaque);
            using var opaqueData = opaqueImage.Encode(SKEncodedImageFormat.Webp, quality)
                ?? throw new InvalidOperationException("texture could not be encoded as WebP");
            return opaqueData.ToArray();
        }
        using var image = SKImage.FromBitmap(decoded);
        using var data = image.Encode(SKEncodedImageFormat.Webp, quality)
            ?? throw new InvalidOperationException("texture could not be encoded as WebP");
        return data.ToArray();
    }

    private MeshBuilder? BuildMesh(MeshPart part, Dictionary<string, MaterialBuilder> materials)
    {
        UStaticMesh staticMesh;
        try
        {
            staticMesh = assets.Provider.LoadPackageObject<UStaticMesh>(part.MeshPath);
        }
        catch (Exception e)
        {
            log.LogWarning("mesh {Mesh} failed to load: {Error}", part.MeshPath, e.Message);
            return null;
        }

        if (!staticMesh.TryConvert(out var converted) || converted.LODs.Count == 0)
        {
            log.LogWarning("mesh {Mesh} failed to convert", part.MeshPath);
            return null;
        }

        using (converted)
        {
            var lod = converted.LODs[0];
            var verts = lod.Verts;
            var indices = lod.Indices.Value;
            var builder = new MeshBuilder(staticMesh.Name);

            foreach (var section in lod.Sections.Value)
            {
                if (!section.IsValid) continue;

                var materialPath = section.MaterialIndex < part.MaterialOverrides.Count
                    ? part.MaterialOverrides[section.MaterialIndex]
                    : null;
                var material = materialPath is not null
                    ? Load<UMaterialInterface>(materialPath)
                    : section.Material?.Load<UMaterialInterface>();

                var primitive = builder.UsePrimitive(Material(material, materials));
                for (var face = 0; face < section.NumFaces; face++)
                {
                    var i = section.FirstIndex + face * 3;
                    primitive.AddTriangle(Vertex(verts[indices[i]]), Vertex(verts[indices[i + 1]]), Vertex(verts[indices[i + 2]]));
                }
            }

            return builder;
        }
    }

    private static VertexBuilder Vertex(CMeshVertex v)
    {
        var position = new Vector3(v.Position.X, v.Position.Z, v.Position.Y) * CmToM;
        var normal = new Vector3(v.Normal.X, v.Normal.Z, v.Normal.Y);
        normal = normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : Vector3.UnitY;
        return new VertexBuilder(new VertexPositionNormal(position, normal), new VertexTexture1(new Vector2(v.UV.U, v.UV.V)));
    }

    private sealed record ConstantLook(Vector4 BaseColor, Vector3? Emissive, float Metallic, float Roughness);

    /// <summary>
    /// Base <c>Material</c> assets whose look lives entirely in the shader graph: no diffuse
    /// texture, no color/scalar parameters, so <see cref="CMaterialParams2"/> comes back empty and
    /// they would export flat white. Keyed by name because the pak exposes nothing else to tell
    /// them apart. Factors are linear, as glTF expects.
    /// </summary>
    private static readonly Dictionary<string, ConstantLook> ConstantLooks = new(StringComparer.OrdinalIgnoreCase)
    {
        // Lamp lens: warm glowing white (LightIntensity 2.5 on the _Inst variant in game).
        ["M_Streetlamp"] = new(new Vector4(1, 0.95f, 0.83f, 1), new Vector3(1, 0.90f, 0.68f), 0, 0.5f),
        ["M_Streetlamp_Inst"] = new(new Vector4(1, 0.95f, 0.83f, 1), new Vector3(1, 0.90f, 0.68f), 0, 0.5f),
        // Full metal, near mirror-smooth.
        ["Mirror_Mat"] = new(new Vector4(0.68f, 0.76f, 0.83f, 1), null, 1, 0.03f),
        // Near-black CRT glass with a faint glow.
        ["Mat_TVScreen"] = new(new Vector4(0.012f, 0.018f, 0.024f, 1), new Vector3(0.01f, 0.02f, 0.025f), 0.25f, 0.15f),
    };

    private MaterialBuilder Material(UMaterialInterface? material, Dictionary<string, MaterialBuilder> cache)
    {
        var key = material?.GetPathName() ?? "";
        if (cache.TryGetValue(key, out var cached)) return cached;

        var builder = new MaterialBuilder(material?.Name ?? "default").WithMetallicRoughnessShader()
            .WithMetallicRoughness(0, 0.8f);
        if (material is not null && ConstantLooks.TryGetValue(material.Name, out var look))
        {
            builder.WithBaseColor(look.BaseColor);
            if (look.Emissive is { } emissive) builder.WithEmissive(emissive);
            builder.WithMetallicRoughness(look.Metallic, look.Roughness);
        }
        else if (material is not null)
        {
            var parameters = new CMaterialParams2();
            material.GetParams(parameters, EMaterialFormat.AllLayers);

            var tint = DiffuseTint(parameters) is { } color ? new Vector4(color.R, color.G, color.B, 1) : Vector4.One;

            var texture = DiffuseTexture(parameters);
            var image = texture is not null ? Png(texture) : null;

            if (parameters.IsTranslucent)
            {
                tint.W = 0.35f;
                builder.WithAlpha(AlphaMode.BLEND, 0.5f);
            }

            if (image is { } png) builder.WithBaseColor(png, tint);
            else builder.WithBaseColor(tint);
        }
        else
        {
            builder.WithBaseColor(new Vector4(0.8f, 0.8f, 0.8f, 1));
        }

        return cache[key] = builder;
    }

    /// <summary>CUE4Parse's known tint names, then any color named like a base-color tint —
    /// MotorTown's MI_Matte* family is a white texture times <c>BaseColor_Tint</c> (linear, as glTF wants).</summary>
    private static FLinearColor? DiffuseTint(CMaterialParams2 parameters)
    {
        foreach (var names in CMaterialParams2.DiffuseColors)
        {
            if (parameters.TryGetLinearColor(out var known, names)) return known;
        }
        foreach (var (name, color) in parameters.Colors)
        {
            if (name.Contains("BaseColor", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Diffuse", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Albedo", StringComparison.OrdinalIgnoreCase))
                return color;
        }
        return null;
    }

    private static readonly string[] NonColorHints = ["emissive", "normal", "rough", "metal", "mask", "orm", "ao", "height", "opacity"];

    /// <summary>CUE4Parse's known diffuse names first (every group, then its fallback), then any
    /// parameter named like base color (<c>PM_Diffuse</c> on Synty parent materials such as
    /// Mat_PolygonShops_01_A, <c>BaseTexture</c> on <c>M_GenericBase</c>), then the first texture
    /// that isn't obviously a non-color map.</summary>
    private static UTexture? DiffuseTexture(CMaterialParams2 parameters)
    {
        foreach (var names in CMaterialParams2.Diffuse)
        {
            if (parameters.TryGetTexture2d(out var known, names)) return known;
        }
        if (parameters.TryGetTexture2d(out var fallback, CMaterialParams2.FallbackDiffuse)) return fallback;

        static bool Has(string name, params string[] hints) =>
            hints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));

        var textures = parameters.Textures.Where(t => t.Value is UTexture).ToList();
        var byName = textures.FirstOrDefault(t => Has(t.Key, "diffuse", "basecolor", "base_color", "basetexture", "albedo"));
        if (byName.Value is UTexture named) return named;
        return textures.FirstOrDefault(t => !Has(t.Key, NonColorHints) && !Has(t.Value.Name, NonColorHints)).Value as UTexture;
    }

    /// <summary>A standalone texture as PNG (downscaled to the max texture size). Not
    /// thread-safe, like <see cref="Export"/>.</summary>
    public byte[]? TexturePng(string texturePath) =>
        Load<UTexture>(texturePath) is { } texture ? Png(texture)?.Content.ToArray() : null;

    private MemoryImage? Png(UTexture texture) => _textures.GetOrAdd(texture.GetPathName(), _ =>
    {
        try
        {
            var decoded = texture.Decode(maxTextureSize, assets.Provider.Versions.Platform);
            var bytes = decoded?.Encode(ETextureFormat.Png, false, out _);
            return bytes is null ? (MemoryImage?)null : new MemoryImage(bytes);
        }
        catch (Exception e)
        {
            log.LogWarning("texture {Texture} failed to decode: {Error}", texture.Name, e.Message);
            return null;
        }
    });

    private T? Load<T>(string path) where T : CUE4Parse.UE4.Assets.Exports.UObject
    {
        try
        {
            return assets.Provider.LoadPackageObject<T>(path);
        }
        catch (Exception e)
        {
            log.LogWarning("{Path} failed to load: {Error}", path, e.Message);
            return null;
        }
    }
}
