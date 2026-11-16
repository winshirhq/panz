using System.Text.Json;

namespace Panz.Core.Rules.Derive;

/// <summary>
/// 读 <c>pending.json</c>。字段形状由 <c>build.ps1:1637–1643</c> 决定：
/// <c>{ v, generatedAt, snapshotT, count, items[] }</c>。
///
/// 用 <see cref="JsonDocument"/> 手读而不是反序列化到类型：AOT + trimming 下
/// 反射式反序列化要额外配 source generator，为这几个字段不值得。
/// </summary>
public static class PendingDocument
{
    public static List<PendingItem> Load(string jsonPath)
    {
        var items = new List<PendingItem>();

        if (!File.Exists(jsonPath))
            return items;

        using var doc = JsonDocument.Parse(File.ReadAllBytes(jsonPath));

        if (!doc.RootElement.TryGetProperty("items", out var array) || array.ValueKind != JsonValueKind.Array)
            return items;

        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            items.Add(new PendingItem(
                Path: Str(item, "Path"),
                Alloc: Long(item, "Alloc"),
                RawAlloc: Long(item, "RawAlloc"),
                OwnAlloc: Long(item, "OwnAlloc"),
                Files: (int)Long(item, "Files"),
                GuessCat: Str(item, "GuessCat"),
                SubCat: Str(item, "SubCat"),
                WideParent: Str(item, "WideParent"),
                Reason: Str(item, "Reason")));
        }

        return items;
    }

    private static string Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static long Long(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n
            : 0;
}
