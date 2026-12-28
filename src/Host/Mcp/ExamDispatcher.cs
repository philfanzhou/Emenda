using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Emenda.Database;
using Emenda.Host.Services.Reports;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace Emenda.Host.Mcp;

internal sealed record ExamImage(object Metadata, byte[] Bytes, string Mime);

internal static class ExamInput
{
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static T Read<T>(this JsonElement payload) where T : class =>
        payload.Deserialize<T>(Strict) ?? throw new ExtractionException("invalid_payload");
}

internal interface IExamHandler
{
    IReadOnlyCollection<string> Operations { get; }
    bool Authorized(ExamDelegation call) => true;
    Task<string?> BaseVersionAsync(ExamDelegation call, CancellationToken ct) => Task.FromResult<string?>(null);
    Task<object> ExecuteAsync(ExamDelegation call, JsonElement payload, CancellationToken ct);
}

internal sealed class ExamDispatcher(MistakeDbContext db, IConfiguration config, IEnumerable<IExamHandler> handlers)
{
    private static readonly Dictionary<string, JsonElement> Policies = Load();
    private static Dictionary<string, JsonElement> Load()
    {
        using var stream = typeof(ExamDispatcher).Assembly.GetManifestResourceStream("Emenda.Mcp.Exam.v1")
            ?? throw new InvalidOperationException("Missing private exam contract.");
        using var descriptor = JsonDocument.Parse(stream);
        using var extra = typeof(ExamDispatcher).Assembly.GetManifestResourceStream("Emenda.Mcp.ExamRecord.v1")
            ?? throw new InvalidOperationException("Missing private record contract.");
        using var records = JsonDocument.Parse(extra);
        return descriptor.RootElement.GetProperty("operations").EnumerateArray()
            .Concat(records.RootElement.GetProperty("operations").EnumerateArray())
            .ToDictionary(op => op.GetProperty("name").GetString()!, op => op.Clone(), StringComparer.Ordinal);
    }

    internal static bool Enabled(IConfiguration config, string caller) =>
        config.GetValue<bool>("Emenda:Mcp:ExamOperations") && !string.IsNullOrWhiteSpace(caller) &&
        caller == config["Emenda:Mcp:ExamCaller"];
    internal static bool Known(string operation) => Policies.ContainsKey(operation);

    internal void Describe(string caller, List<Tool> tools, JsonObject descriptor)
    {
        if (!Enabled(config, caller)) return;
        foreach (var name in handlers.SelectMany(h => h.Operations).Order(StringComparer.Ordinal))
        {
            var policy = Policies[name];
            tools.Add(new Tool { Name = name, InputSchema = policy.GetProperty("inputSchema") });
            descriptor["operations"]!.AsArray().Add(JsonObject.Create(policy));
        }
    }

    private static CallToolResult Result(object value) => new()
    {
        Content = new List<ContentBlock> { new TextContentBlock { Text = JsonSerializer.Serialize(value, JsonSerializerOptions.Web) } }
    };

    internal async Task<CallToolResult> InvokeAsync(ExamDelegation call, CallToolRequestParams input, CancellationToken ct)
    {
        try
        {
            if (call.Operation != input.Name || !Enabled(config, call.Caller) || call.Caller != db.CallerScope ||
                !Policies.TryGetValue(call.Operation, out var policy) ||
                handlers.SingleOrDefault(h => h.Operations.Contains(call.Operation)) is not { } handler ||
                !handler.Authorized(call))
                throw new ExtractionException("invalid_delegation", 403);
            var bytes = call.VerifyArguments(input.Arguments);
            var payload = ExamTransport.Parse(bytes);
            if (handler is ExamRecordHandler records)
                return Result(await records.ExecuteAsync(call, payload, ct));
            if (policy.GetProperty("effect").ValueEquals("write"))
            {
                var response = await new ExamTransport(db, config).WriteAsync(call, payload, bytes.Length, handler, ct);
                return Result(response);
            }
            if (call.Exam != Guid.Empty && !await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value" FROM student_exam
                WHERE student_id={call.Student} AND id={call.Exam} AND subject={call.Subject}
                """).AnyAsync(ct)) throw new ExtractionException("exam_not_found", 404);
            var data = await handler.ExecuteAsync(call, payload, ct);
            if (!handler.Authorized(call)) throw new ExtractionException("invalid_delegation", 403);
            if (data is ExamImage image)
            {
                var result = Result(new { success = true, requestId = call.Request, data = image.Metadata });
                result.Content.Add(ImageContentBlock.FromBytes(image.Bytes, image.Mime));
                return result;
            }
            return Result(new { success = true, requestId = call.Request, data });
        }
        catch (Exception ex) when (ExamRecordWire.IsRecord(call.Operation) && !ct.IsCancellationRequested)
        {
            return Result(ExamRecordWire.Failure(call, ex));
        }
        catch (ExamReportStore.Conflict ex)
        {
            ExamPilot.Count(ExamPilot.Outcome.Conflict);
            return Result(new { success = false, requestId = call.Request, errorCode = ex.Message, status = 409,
                issues = new[] { ExamReportHandler.Issue(ex.Message, currentRevision: ex.CurrentRevision) } });
        }
        catch (ReportDocument.Invalid ex)
        {
            return Result(new { success = false, requestId = call.Request, errorCode = ex.Message, status = 422,
                issues = new[] { ExamReportHandler.Issue(ex.Message, ex.Line, ex.Column, page: ex.Page, itemId: ex.ItemId) } });
        }
        catch (ExtractionException ex) when (ex.Status == 403)
        {
            ExamPilot.Count(ExamPilot.Outcome.Denied);
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "Exam operation unavailable." }] };
        }
        catch (ExtractionException ex)
        {
            if (ex.Status == 409) ExamPilot.Count(ExamPilot.Outcome.Conflict);
            if (call.Operation.Contains("report", StringComparison.Ordinal) || call.Operation == "validate_exam_analysis")
                return Result(new { success = false, requestId = call.Request, errorCode = ex.Code, status = ex.Status,
                    issues = new[] { ExamReportHandler.Issue(ex.Code) } });
            return Result(new { success = false, requestId = call.Request, errorCode = ex.Code, status = ex.Status });
        }
        catch (JsonException) { return Result(new { success = false, errorCode = "invalid_payload", status = 400 }); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "Exam operation unavailable." }] };
        }
    }
}
