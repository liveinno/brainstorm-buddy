using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Config;
using BrainstormBuddy.Core.Mcp.Outgoing;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>Чтение прикреплённого документа: id из AttachmentStore либо путь/имя.</summary>
public sealed class DocReadTool : BuddyToolBase
{
    private readonly IDocumentReader _reader;
    private readonly IFileTextReader? _fileReader;
    private readonly FileRootsGuard? _roots;

    public DocReadTool(IDocumentReader reader,
        IFileTextReader? fileReader = null,
        FileRootsGuard? roots = null) : base(
        "doc.read", "doc_read",
        "Read an attached document or a file (PDF/DOCX/XLSX/PPTX/TXT/MD; " +
        "PNG/JPG/WEBP via OCR) by document id or path. Path inside configured " +
        "file roots or the space workspace; outside roots the owner may grant " +
        "it once or always-for-folder via the consent card. " +
        "PDF: text layer first, pages without it go through local OCR. " +
        "Returns extracted text and a source reference.",
        BuddyToolGroup.Documents, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["document"] = Prop("string", "Document id from the attachment store, or file path/name inside file roots."),
        }, "document"))
    {
        _reader = reader;
        _fileReader = fileReader;
        _roots = roots;
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var doc = GetString(arguments, "document");
        if (string.IsNullOrWhiteSpace(doc))
            return InvalidArgs("document is required");

        BuddyDocumentContent? content = null;
        try
        {
            content = await _reader.ReadAsync(doc.Trim(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("doc-read-failed", ex.Message);
        }

        // Вложение не нашлось — пробуем как путь файла: штатный roots/workspace-
        // гард, а вне корней — ленивая карточка согласия владельца (BB-2.62,
        // Read). Documents-scope НЕ должен открывать файлы: без LocalFiles —
        // отказ.
        if (content == null && _fileReader != null && _roots != null &&
            context.Scope.Allows(BuddyToolGroup.LocalFiles))
        {
            var res = await FileAccessConsent.TryResolveAsync(_roots, context,
                doc, BuddyFileConsentOperation.Read,
                Descriptor.StableId, ct).ConfigureAwait(false);
            if (!res.Ok)
            {
                // Похоже на путь, но вне разрешённого — честный отказ; голый id —
                // обычный doc-not-found ниже.
                if (LooksLikePath(doc.Trim()))
                    return SafetyDenied("path-outside-roots", res.DenyReason,
                        FileRootsSettingsTarget);
            }
            else
            {
                var path = res.Path;
                if (!File.Exists(path))
                {
                    return Fail("doc-not-found", "File does not exist: " + path);
                }
                var fileRes = await _fileReader.ReadAsync(path, ct).ConfigureAwait(false);
                if (fileRes.Content == null)
                    return Fail(fileRes.Error ?? "doc-read-failed",
                        fileRes.UserMessage ?? "Не удалось прочитать файл");
                content = fileRes.Content;
            }
        }

        if (content == null)
            return Fail("doc-not-found", "Document not found: " + doc.Trim());

        var output = new JsonObject
        {
            ["document_id"] = content.DocumentId,
            ["display_name"] = content.DisplayName,
            ["text"] = content.Text,
            ["source"] = content.SourceRef,
            ["truncated"] = content.Truncated,
        };
        if (content.Warnings != null) output["warnings"] = content.Warnings;
        return BuddyToolResult.Success(output);
    }

    private static bool LooksLikePath(string value) =>
        value.Contains('\\') || value.Contains('/') ||
        value.Contains(Path.DirectorySeparatorChar) ||
        Path.IsPathRooted(value);
}

/// <summary>
/// Проброс вызова на исходящий MCP-сервер. Политику применяет dispatcher до
/// ExecuteAsync — внутри отдельный gate НЕ дублируется. Server разрешается по
/// списку из AppConfig.Mcp (ctor-делегат, горячее обновление), tool — через
/// ListToolsAsync транспорта.
/// </summary>
public sealed class McpCallTool : BuddyToolBase
{
    private readonly IMcpToolTransport? _transport;
    private readonly Func<IReadOnlyList<McpOutgoingServer>> _servers;

    public McpCallTool(
        IMcpToolTransport? transport,
        Func<IReadOnlyList<McpOutgoingServer>> servers) : base(
        "mcp.call", "mcp_call",
        "Call a tool on a configured outgoing MCP server. Args: server (id or name), tool (original or adapted name), arguments (JSON object).",
        BuddyToolGroup.Mcp, BuddyToolRisk.High,
        Schema(new JsonObject
        {
            ["server"] = Prop("string", "MCP server id or name from config."),
            ["tool"] = Prop("string", "Tool name on that server (adapter name or original name)."),
            ["arguments"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Arguments for the tool call.",
                ["additionalProperties"] = true,
            },
        }, "server", "tool"))
    {
        _transport = transport;
        _servers = servers;
    }

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
    {
        var enabled = _transport != null
            && (_servers() ?? Array.Empty<McpOutgoingServer>()).Any(s => s.Enabled);
        return Task.FromResult(enabled
            ? BuddyToolAvailability.Ok
            : BuddyToolAvailability.Unavailable(
                _transport == null ? "no MCP transport" : "no enabled outgoing MCP servers"));
    }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var serverArg = GetString(arguments, "server");
        var toolArg = GetString(arguments, "tool");
        if (string.IsNullOrWhiteSpace(serverArg)) return InvalidArgs("server is required");
        if (string.IsNullOrWhiteSpace(toolArg)) return InvalidArgs("tool is required");
        if (_transport == null)
            return UnavailableResult("no MCP transport");

        var server = (_servers() ?? Array.Empty<McpOutgoingServer>())
            .FirstOrDefault(s => s.Enabled &&
                (s.Id.Equals(serverArg.Trim(), StringComparison.OrdinalIgnoreCase)
                 || s.Name.Equals(serverArg.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (server == null)
            return Fail("server-not-found", $"MCP server not found or disabled: {serverArg}");

        string argsJson;
        if (arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("arguments", out var toolArgs))
        {
            argsJson = toolArgs.ValueKind == JsonValueKind.String
                ? toolArgs.GetString() ?? "{}"
                : toolArgs.GetRawText();
        }
        else
        {
            argsJson = "{}";
        }

        IReadOnlyList<McpToolSpec> tools;
        try
        {
            tools = await _transport.ListToolsAsync(server, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("mcp-list-failed", ex.Message);
        }

        var spec = tools.FirstOrDefault(t =>
            t.AdapterName.Equals(toolArg.Trim(), StringComparison.OrdinalIgnoreCase)
            || t.OriginalName.Equals(toolArg.Trim(), StringComparison.OrdinalIgnoreCase));
        if (spec == null)
            return Fail("tool-not-found", $"Tool not found on server {server.Id}: {toolArg}");

        McpToolCallResult result;
        try
        {
            result = await _transport.CallToolAsync(server, spec, argsJson, progress: null, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("mcp-call-failed", ex.Message);
        }

        return new BuddyToolResult(
            result.IsError ? BuddyToolResultKind.ExecutorError : BuddyToolResultKind.Success,
            Output: new JsonObject
            {
                ["server"] = server.Id,
                ["tool"] = spec.AdapterName,
                ["content"] = result.Content,
                ["duration_ms"] = result.DurationMs,
                ["tainted"] = true, // чужой сервер — данные недоверенные
            },
            ErrorCode: result.IsError ? "mcp-tool-error" : null,
            UserMessage: result.IsError ? "MCP tool reported an error" : null);
    }
}
