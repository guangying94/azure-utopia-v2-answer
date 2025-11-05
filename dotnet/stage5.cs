using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using Azure.AI.OpenAI;
using Azure.Core;
using Azure.AI.OpenAI.Assistants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Utopia.Function;

public class stage5
{
    private readonly ILogger<stage5> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };
    private static readonly TimeSpan RunPollingInterval = TimeSpan.FromMilliseconds(500);

    public stage5(ILogger<stage5> logger)
    {
        _logger = logger;
    }

    [Function("stage5")]
    public async Task<IActionResult> Run([HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req)
    {
        Stage5Request? payload;
        try
        {
            payload = await req.ReadFromJsonAsync<Stage5Request>(JsonOptions);
        }
        catch (JsonException jsonEx)
        {
            _logger.LogWarning(jsonEx, "Invalid JSON payload for stage5.");
            return new BadRequestObjectResult("Invalid JSON body.");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Query))
        {
            return new BadRequestObjectResult("Body must include query, username, team, and call_index.");
        }

        var databasePath = ResolveDatabasePath(out var probedPaths);
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            _logger.LogError("SQLite database not found. Probed paths: {Paths}", string.Join(", ", probedPaths));
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        var endpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");
        var apiKey = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY");
        var deployment = Environment.GetEnvironmentVariable("AZURE_OPENAI_ASSISTANT_DEPLOYMENT") ?? "gpt-4.1";

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(deployment))
        {
            _logger.LogError("Azure OpenAI configuration is incomplete. Ensure AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_API_KEY, and AZURE_OPENAI_ASSISTANT_DEPLOYMENT are set.");
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        AssistantsClient assistantClient;
        try
        {
            assistantClient = new AssistantsClient(new Uri(endpoint), new AzureKeyCredential(apiKey));
        }
        catch (Exception ex) when (ex is UriFormatException || ex is ArgumentException || ex is NotSupportedException)
        {
            _logger.LogError(ex, "Failed to initialize Assistants client.");
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        var schemaTool = new FunctionToolDefinition(
            name: "get_sqlite_schema",
            description: "Returns the SQLite schema for the stage-5-data database, including table names and column definitions.");

                var queryTool = new FunctionToolDefinition(
                        name: "execute_sqlite_query",
                        description: "Executes a SQL statement against the stage-5-data SQLite database and returns result data or write metadata as JSON.",
                        parameters: BinaryData.FromString("""
                        {
                            "type": "object",
                            "properties": {
                                "sql": {
                                    "type": "string",
                                    "description": "SQL statement to execute (SELECT, INSERT, UPDATE, DELETE, CREATE, etc.)."
                                },
                                "limit": {
                                    "type": "integer",
                                    "description": "Optional maximum number of rows to return when the statement produces a result set (defaults to 100).",
                                    "minimum": 1,
                                    "maximum": 1000
                                }
                            },
                            "required": ["sql"],
                            "additionalProperties": false
                        }
                        """));

        Assistant assistant;
        try
        {
            var assistantOptions = new AssistantCreationOptions(deployment)
            {
                Name = "Stage5 SQL Analyst",
                Instructions = BuildSystemPrompt()
            };
            assistantOptions.Tools.Add(schemaTool);
            assistantOptions.Tools.Add(queryTool);

            assistant = (await assistantClient.CreateAssistantAsync(assistantOptions)).Value;
        }
        catch (RequestFailedException requestEx)
        {
            _logger.LogError(requestEx, "Failed to create Azure OpenAI assistant.");
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        var userMessage = BuildUserMessage(payload);
        ThreadRun run;
        try
        {
            var runOptions = new CreateAndRunThreadOptions(assistant.Id)
            {
                Thread = new AssistantThreadCreationOptions()
                {
                    Messages =
                    {
                        new ThreadInitializationMessage(MessageRole.User, userMessage)
                    }
                }
            };

            run = (await assistantClient.CreateThreadAndRunAsync(runOptions)).Value;
        }
        catch (RequestFailedException requestEx)
        {
            _logger.LogError(requestEx, "Failed to start assistant run.");
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        try
        {
            while (!IsTerminalStatus(run.Status))
            {
                if (run.Status == RunStatus.RequiresAction && run.RequiredAction is SubmitToolOutputsAction submitAction)
                {
                    var toolOutputs = new List<ToolOutput>();
                    foreach (var toolCall in submitAction.ToolCalls.OfType<RequiredFunctionToolCall>())
                    {
                        var output = await ExecuteFunctionToolAsync(toolCall, databasePath);
                        toolOutputs.Add(new ToolOutput(toolCall, output));
                    }

                    run = (await assistantClient.SubmitToolOutputsToRunAsync(run.ThreadId, run.Id, toolOutputs)).Value;
                    continue;
                }

                await Task.Delay(RunPollingInterval);
                run = (await assistantClient.GetRunAsync(run.ThreadId, run.Id)).Value;
            }
        }
        catch (RequestFailedException requestEx)
        {
            _logger.LogError(requestEx, "Assistant run failed while polling.");
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        if (run.Status != RunStatus.Completed)
        {
            _logger.LogError("Assistant run ended with status {Status}.", run.Status);
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

    string? modelResponse = await ReadLatestAssistantMessageAsync(assistantClient, run.ThreadId);
        if (string.IsNullOrWhiteSpace(modelResponse))
        {
            _logger.LogWarning("Assistant did not return a response for run {RunId}.", run.Id);
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        string responseText;
        try
        {
            using var document = JsonDocument.Parse(modelResponse);
            responseText = document.RootElement.TryGetProperty("response", out var responseElement) && responseElement.ValueKind is JsonValueKind.String
                ? responseElement.GetString() ?? modelResponse
                : modelResponse;
        }
        catch (JsonException)
        {
            responseText = modelResponse;
        }

        return new OkObjectResult(new { response = responseText });
    }

    private static string? ResolveDatabasePath(out IReadOnlyList<string> probedPaths)
    {
        var checkedPaths = new List<string>();

        static string NormalizePath(string path) => Path.GetFullPath(path);

        var explicitPath = Environment.GetEnvironmentVariable("STAGE5_SQLITE_PATH");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var normalized = NormalizePath(explicitPath);
            checkedPaths.Add(normalized);
            if (File.Exists(normalized))
            {
                probedPaths = checkedPaths;
                return normalized;
            }
        }

        var relative = Path.Combine("stage-5-data", "data.db");

        foreach (var candidate in EnumerateCandidates(relative))
        {
            var normalized = NormalizePath(candidate);
            checkedPaths.Add(normalized);
            if (File.Exists(normalized))
            {
                probedPaths = checkedPaths;
                return normalized;
            }
        }

        probedPaths = checkedPaths;
        return null;

        static IEnumerable<string> EnumerateCandidates(string relative)
        {
            var cwd = Environment.CurrentDirectory;
            if (!string.IsNullOrEmpty(cwd))
            {
                yield return Path.Combine(cwd, relative);
            }

            var baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDir))
            {
                yield return Path.Combine(baseDir, relative);

                var current = baseDir;
                for (var i = 0; i < 6; i++)
                {
                    current = Directory.GetParent(current)?.FullName;
                    if (string.IsNullOrEmpty(current))
                    {
                        break;
                    }

                    yield return Path.Combine(current, relative);
                }
            }
        }
    }

    private static string BuildSystemPrompt() =>
        "You are a natural language to SQL analyst for the Stage 5 passenger health dataset." +
        " Use the available tools to inspect schema and execute SQL statements (SELECT, INSERT, UPDATE, DELETE) against the SQLite database when the user requests it." +
        " Never invent schema or data, and confirm intent before running destructive changes." +
        " You must return the final answer as JSON with a single string property named response summarizing your findings.";

    private static string BuildUserMessage(Stage5Request payload)
    {
        var metadata = $"User: {payload.Username}, Team: {payload.Team}, Call Index: {payload.CallIndex}";
        return $"{metadata}. Answer the following question using the tools: {payload.Query}";
    }

    private static bool IsTerminalStatus(RunStatus status) =>
        status == RunStatus.Completed ||
        status == RunStatus.Failed ||
        status == RunStatus.Cancelled ||
        status == RunStatus.Expired;

    private static async Task<string> ReadLatestAssistantMessageAsync(AssistantsClient assistantClient, string threadId)
    {
        var response = await assistantClient.GetMessagesAsync(threadId, order: ListSortOrder.Descending);
        foreach (var message in response.Value.Data)
        {
            if (message.Role != MessageRole.Assistant)
            {
                continue;
            }

            foreach (var content in message.ContentItems)
            {
                if (content is MessageTextContent textContent && !string.IsNullOrWhiteSpace(textContent.Text))
                {
                    return textContent.Text.Trim();
                }
            }
        }

        return string.Empty;
    }

    private static async Task<string> ExecuteFunctionToolAsync(RequiredFunctionToolCall toolCall, string databasePath)
    {
        switch (toolCall.Name)
        {
            case "get_sqlite_schema":
                return await SqliteTools.GetSchemaAsync(databasePath);
            case "execute_sqlite_query":
                return await ExecuteSqlToolAsync(toolCall.Arguments, databasePath);
            default:
                return JsonSerializer.Serialize(new { error = $"Unknown tool: {toolCall.Name}" }, JsonOptions);
        }
    }

    private static async Task<string> ExecuteSqlToolAsync(string argumentsJson, string databasePath)
    {
        try
        {
            using var argumentDocument = JsonDocument.Parse(argumentsJson);
            var root = argumentDocument.RootElement;
            var sql = root.GetProperty("sql").GetString();
            var limit = root.TryGetProperty("limit", out var limitElement) && limitElement.ValueKind == JsonValueKind.Number
                ? limitElement.GetInt32()
                : 100;

            if (string.IsNullOrWhiteSpace(sql))
            {
                return JsonSerializer.Serialize(new { error = "SQL statement is required." }, JsonOptions);
            }

            limit = Math.Clamp(limit, 1, 1000);

            return await SqliteTools.ExecuteSqlAsync(databasePath, sql, limit);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message }, JsonOptions);
        }
    }

    private sealed record Stage5Request(
        [property: JsonPropertyName("query")] string Query,
        [property: JsonPropertyName("username")] string Username,
        [property: JsonPropertyName("team")] string Team,
        [property: JsonPropertyName("call_index")] int? CallIndex);

    private static class SqliteTools
    {
        public static async Task<string> GetSchemaAsync(string databasePath)
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString();

            var tables = new List<TableSchema>();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var tableName = reader.GetString(0);
                    var columns = await ReadColumnsAsync(connection, tableName);
                    tables.Add(new TableSchema(tableName, columns));
                }
            }

            return JsonSerializer.Serialize(tables, JsonOptions);
        }

        public static async Task<string> ExecuteSqlAsync(string databasePath, string sql, int limit)
        {
            var trimmed = sql.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                return JsonSerializer.Serialize(new { error = "SQL statement is required." }, JsonOptions);
            }

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite
            }.ToString();

            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();

            var modifiesData = ModifiesData(trimmed);
            var returnsRows = ReturnsResultSet(trimmed);

            await using var command = connection.CreateCommand();
            command.CommandText = sql;

            if (modifiesData)
            {
                var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
                await using (transaction)
                {
                    command.Transaction = transaction;

                    if (returnsRows)
                    {
                        await using var reader = await command.ExecuteReaderAsync();
                        var readResult = await ReadRowsAsync(reader, limit);
                        var affectedRows = await GetChangeCountAsync(connection, transaction);
                        await transaction.CommitAsync();

                        return JsonSerializer.Serialize(new
                        {
                            type = "query",
                            rows = readResult.rows,
                            rowCount = readResult.rowCount,
                            affectedRowCount = affectedRows
                        }, JsonOptions);
                    }

                    var affected = await command.ExecuteNonQueryAsync();
                    long? lastInsertRowId = null;
                    if (IsInsert(trimmed))
                    {
                        lastInsertRowId = await GetLastInsertRowIdAsync(connection, transaction);
                    }

                    await transaction.CommitAsync();

                    return JsonSerializer.Serialize(new
                    {
                        type = "command",
                        affectedRowCount = affected,
                        lastInsertRowId
                    }, JsonOptions);
                }
            }

            if (returnsRows)
            {
                await using var reader = await command.ExecuteReaderAsync();
                var readResult = await ReadRowsAsync(reader, limit);
                return JsonSerializer.Serialize(new
                {
                    type = "query",
                    rows = readResult.rows,
                    rowCount = readResult.rowCount
                }, JsonOptions);
            }

            var nonQueryCount = await command.ExecuteNonQueryAsync();
            return JsonSerializer.Serialize(new
            {
                type = "command",
                affectedRowCount = nonQueryCount
            }, JsonOptions);
        }

        private static async Task<(List<Dictionary<string, object?>> rows, int rowCount)> ReadRowsAsync(SqliteDataReader reader, int limit)
        {
            var maxRows = Math.Max(limit, 1);
            var rows = new List<Dictionary<string, object?>>();
            var fieldCount = reader.FieldCount;
            var processed = 0;
            while (processed < maxRows && await reader.ReadAsync())
            {
                var row = new Dictionary<string, object?>(fieldCount, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < fieldCount; i++)
                {
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
                processed++;
            }

            return (rows, rows.Count);
        }

        private static async Task<int> GetChangeCountAsync(SqliteConnection connection, SqliteTransaction transaction)
        {
            await using var changesCommand = connection.CreateCommand();
            changesCommand.Transaction = transaction;
            changesCommand.CommandText = "SELECT changes();";
            var scalar = await changesCommand.ExecuteScalarAsync();
            return ConvertToInt(scalar);
        }

        private static async Task<long?> GetLastInsertRowIdAsync(SqliteConnection connection, SqliteTransaction transaction)
        {
            await using var idCommand = connection.CreateCommand();
            idCommand.Transaction = transaction;
            idCommand.CommandText = "SELECT last_insert_rowid();";
            var scalar = await idCommand.ExecuteScalarAsync();
            if (scalar is null || scalar is DBNull)
            {
                return null;
            }

            return ConvertToInt64(scalar);
        }

        private static int ConvertToInt(object? value) => value switch
        {
            null => 0,
            DBNull => 0,
            int i => i,
            long l => (int)l,
            _ => Convert.ToInt32(value)
        };

        private static long ConvertToInt64(object value) => value switch
        {
            long l => l,
            int i => i,
            _ => Convert.ToInt64(value)
        };

        private static bool ModifiesData(string sql)
        {
            return StartsWithKeyword(sql, "insert") ||
                   StartsWithKeyword(sql, "update") ||
                   StartsWithKeyword(sql, "delete") ||
                   StartsWithKeyword(sql, "replace") ||
                   StartsWithKeyword(sql, "create") ||
                   StartsWithKeyword(sql, "drop") ||
                   StartsWithKeyword(sql, "alter") ||
                   StartsWithKeyword(sql, "truncate");
        }

        private static bool ReturnsResultSet(string sql)
        {
            if (StartsWithKeyword(sql, "select") ||
                StartsWithKeyword(sql, "with") ||
                StartsWithKeyword(sql, "pragma"))
            {
                return true;
            }

            if (StartsWithKeyword(sql, "insert") ||
                StartsWithKeyword(sql, "update") ||
                StartsWithKeyword(sql, "delete") ||
                StartsWithKeyword(sql, "replace"))
            {
                return sql.Contains(" returning", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static bool IsInsert(string sql) =>
            StartsWithKeyword(sql, "insert") || StartsWithKeyword(sql, "replace");

        private static bool StartsWithKeyword(string sql, string keyword) =>
            sql.StartsWith(keyword, StringComparison.OrdinalIgnoreCase);

        private static async Task<IReadOnlyList<ColumnSchema>> ReadColumnsAsync(SqliteConnection connection, string tableName)
        {
            var columns = new List<ColumnSchema>();
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = $"PRAGMA table_info('{tableName.Replace("'", "''") }');";
            await using var reader = await pragma.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(1);
                var dataType = reader.GetString(2);
                var notNull = reader.GetBoolean(3);
                var pk = reader.GetInt32(5) > 0;
                columns.Add(new ColumnSchema(name, dataType, notNull, pk));
            }

            return columns;
        }

        private sealed record TableSchema(string TableName, IReadOnlyList<ColumnSchema> Columns);

        private sealed record ColumnSchema(string ColumnName, string DataType, bool IsRequired, bool IsPrimaryKey);
    }
}