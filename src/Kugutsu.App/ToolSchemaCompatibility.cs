using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Kugutsu.App;

/// <summary>
/// ツール一覧のJSON Schemaにある真偽値スキーマ（任意の値を表す<c>true</c>）を、同じ意味の<c>{}</c>へ置き換える。
/// JsonElement型の項目は<c>true</c>として出力されるが、Claude Code等はスキーマをオブジェクトとして検証し、
/// ツール一覧全体の読み込みに失敗するため。
/// </summary>
internal static class ToolSchemaCompatibility
{
    private static readonly string[] SchemaMapKeywords = ["properties", "patternProperties", "$defs", "definitions"];
    private static readonly string[] SchemaKeywords = ["items", "additionalItems", "contains", "not", "if", "then", "else", "propertyNames"];
    private static readonly string[] SchemaArrayKeywords = ["allOf", "anyOf", "oneOf", "prefixItems"];

    internal static McpRequestHandler<ListToolsRequestParams, ListToolsResult> Filter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            foreach (var tool in result.Tools)
            {
                tool.InputSchema = Normalize(tool.InputSchema);
                if (tool.OutputSchema is { } output) { tool.OutputSchema = Normalize(output); }
            }
            return result;
        };

    internal static JsonElement Normalize(JsonElement schema)
    {
        if (JsonNode.Parse(schema.GetRawText()) is not JsonObject root) { return schema; }
        return Rewrite(root) ? JsonSerializer.SerializeToElement(root) : schema;
    }

    /// <summary>入れ子のスキーマ位置にある真偽値を置き換え、変更があればtrueを返す。</summary>
    private static bool Rewrite(JsonObject schema)
    {
        var changed = false;
        foreach (var keyword in SchemaMapKeywords)
        {
            if (schema[keyword] is not JsonObject map) { continue; }
            foreach (var name in map.Select(pair => pair.Key).ToList())
            { changed |= RewriteSlot(map, name); }
        }
        foreach (var keyword in SchemaKeywords)
        { changed |= RewriteSlot(schema, keyword); }
        foreach (var keyword in SchemaArrayKeywords)
        {
            if (schema[keyword] is not JsonArray array) { continue; }
            for (var i = 0; i < array.Count; i++)
            {
                if (TryReplaceBoolean(array[i], out var replacement)) { array[i] = replacement; changed = true; }
                else if (array[i] is JsonObject nested) { changed |= Rewrite(nested); }
            }
        }
        return changed;
    }

    private static bool RewriteSlot(JsonObject owner, string key)
    {
        var value = owner[key];
        if (TryReplaceBoolean(value, out var replacement)) { owner[key] = replacement; return true; }
        return value is JsonObject nested && Rewrite(nested);
    }

    private static bool TryReplaceBoolean(JsonNode? node, out JsonObject replacement)
    {
        replacement = null!;
        if (node is not JsonValue value || !value.TryGetValue<bool>(out var allowed)) { return false; }
        // trueは任意の値、falseはどの値も許さないスキーマで、それぞれ{}と{"not":{}}が同じ意味になる。
        replacement = allowed ? new JsonObject() : new JsonObject { ["not"] = new JsonObject() };
        return true;
    }
}
