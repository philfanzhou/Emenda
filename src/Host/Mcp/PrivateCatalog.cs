using System.Text.Json;
using System.Text.Json.Nodes;
using Emenda.Host.Security;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Emenda.Host.Mcp;

internal static class PrivateCatalog
{
    internal const string OperationHeader = "X-Emenda-Mcp-Operation";
    internal const string MetadataKey = "ruoyu.study/provider";
    internal sealed record ReadScope(string Caller, string Student, string? Operation);

    // Legacy mcp-read remains a closed set even when other operations are registered.
    private static readonly HashSet<string> Legacy = new(StringComparer.Ordinal)
        { "mistake_summary", "list_mistakes", "get_mistake", "get_mistake_image" };

    private static readonly JsonElement Descriptor = Load();
    private static readonly Dictionary<string, JsonElement> Schemas = Descriptor.GetProperty("operations")
        .EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("inputSchema"));

    private static JsonElement Load()
    {
        using var stream = typeof(PrivateCatalog).Assembly.GetManifestResourceStream("Emenda.Mcp.Provider.v1")
            ?? throw new InvalidOperationException("Missing provider descriptor.");
        var descriptor = JsonSerializer.Deserialize<JsonElement>(stream);
        var operations = descriptor.GetProperty("operations").EnumerateArray().ToArray();
        if (descriptor.GetProperty("version").GetInt32() != 1 ||
            !descriptor.GetProperty("provider").ValueEquals("emenda") ||
            !Legacy.SetEquals(operations.Select(t => t.GetProperty("name").GetString()!)) ||
            operations.Any(t => !t.GetProperty("effect").ValueEquals("read") ||
                t.GetProperty("version").GetInt32() != 1 ||
                !t.GetProperty("permission").ValueEquals(t.GetProperty("name").GetString())))
            throw new InvalidOperationException("Unexpected read contract.");
        return descriptor;
    }

    internal static bool IsOperation(string name) =>
        name is "tools/list" or "resources/list" or "resources/read" || Legacy.Contains(name);

    private static bool Allowed(IServiceProvider? services, string name)
    {
        var http = services?.GetRequiredService<IHttpContextAccessor>().HttpContext;
        return http?.Features.Get<ReadScope>() is { } scope &&
            http.Features.Get<McpKey>() is { } key &&
            scope.Caller == key.Caller && scope.Student == key.StudentId &&
            IsOperation(name) && (scope.Operation == name ||
                (scope.Operation == null && (name == "tools/list" || Legacy.Contains(name))));
    }

    private static bool ExamResources(IServiceProvider services) =>
        services.GetRequiredService<IHttpContextAccessor>().HttpContext?.Features.Get<ReadScope>() is { } scope &&
        ExamDispatcher.Enabled(services.GetRequiredService<IConfiguration>(), scope.Caller);

    private static bool RecordResources(IServiceProvider services) =>
        services.GetRequiredService<IConfiguration>().GetValue<bool>("Emenda:Mcp:ExamRecords");

    internal static void WithPrivateCatalog(this IMcpServerBuilder builder) =>
        builder.WithListResourcesHandler((context, ct) =>
        {
            if (!Allowed(context.Services, "resources/list") || context.Params?.Cursor != null)
                throw new McpException("Resource discovery denied.");
            var bundle = context.Services!.GetRequiredService<TeachingBundle>();
            var listing = bundle.List();
            return ValueTask.FromResult(ExamResources(context.Services!)
                ? context.Services!.GetRequiredService<ExamTeaching>().Include(listing, RecordResources(context.Services!)) : listing);
        }).WithReadResourceHandler((context, ct) =>
        {
            if (!Allowed(context.Services, "resources/read") || context.Params?.Uri is not { } uri)
                throw new McpException("Resource access denied.");
            var bundle = context.Services!.GetRequiredService<TeachingBundle>();
            if (ExamResources(context.Services!) && context.Services!.GetRequiredService<ExamTeaching>()
                .Read(uri, RecordResources(context.Services!)) is { } result) return ValueTask.FromResult(result);
            return ValueTask.FromResult(bundle.Read(uri));
        }).WithRequestFilters(filters =>
        {
            filters.AddListToolsFilter(next => async (context, ct) =>
            {
                if (!Allowed(context.Services, "tools/list")) throw new McpException("Discovery denied.");
                var result = await next(context, ct);
                var tools = result.Tools.Where(t => Legacy.Contains(t.Name)).Select(t => new Tool
                {
                    Name = t.Name, Description = t.Description, Annotations = t.Annotations,
                    InputSchema = Schemas[t.Name]
                }).ToList();
                var descriptor = JsonObject.Create(Descriptor)!;
                var http = context.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext!;
                if (http.Features.Get<ReadScope>() is { Operation: "tools/list" } scope &&
                    ExamDispatcher.Enabled(http.RequestServices.GetRequiredService<IConfiguration>(), scope.Caller))
                    http.RequestServices.GetRequiredService<ExamDispatcher>().Describe(scope.Caller, tools, descriptor);
                return new ListToolsResult
                {
                    Tools = tools,
                    NextCursor = result.NextCursor,
                    Meta = new JsonObject { [MetadataKey] = descriptor }
                };
            });
            filters.AddCallToolFilter(next => async (context, ct) =>
            {
                var http = context.Services?.GetRequiredService<IHttpContextAccessor>().HttpContext;
                if (http?.Features.Get<ExamDelegation>() is { } delegation && context.Params is { } input)
                    return await http.RequestServices.GetRequiredService<ExamDispatcher>().InvokeAsync(delegation, input, ct);
                if (context.Params is not { } request || !Legacy.Contains(request.Name) ||
                    !Allowed(context.Services, request.Name) ||
                    request.Arguments?.Keys.Any(k => !Schemas[request.Name].GetProperty("properties").TryGetProperty(k, out _)) == true)
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = "Operation denied." }]
                    };
                return await next(context, ct);
            });
        });
}
