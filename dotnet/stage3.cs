using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Azure;
using Azure.AI.Agents.Persistent;
using Azure.AI.Projects;
using Azure.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Utopia.Function;

/*

refer to stage2.cs, i want to have the same code, except, i will be calling different assistant id. 
also, the expected request body is as follow:

{
"input": "Excited to board Azure Utopia, Doe, Ms. Jane paid a fare of 34.5 and travels alone...",
"username": "luna_pilot",
"team": "team@example.com",
"call_index": 4
}

the 'input' will be used as the message. 
this azure function will only reply a json with a key 'accepted', which is a boolean answer return from the agent from azure ai foundry.
*/

public class stage3
{
    private readonly ILogger<stage3> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
    private static readonly TimeSpan RunPollingInterval = TimeSpan.FromMilliseconds(500);

    public stage3(ILogger<stage3> logger)
    {
        _logger = logger;
    }

    [Function("stage3")]
    public async Task<IActionResult> Run([HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req)
    {
        Stage3Request? payload;
        try
        {
            payload = await req.ReadFromJsonAsync<Stage3Request>(JsonOptions);
        }
        catch (JsonException jsonEx)
        {
            _logger.LogWarning(jsonEx, "Invalid JSON payload for stage3.");
            return new BadRequestObjectResult("Invalid JSON body.");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Input))
        {
            return new BadRequestObjectResult("Body must include input, username, team, and call_index.");
        }

        var projectEndpoint = Environment.GetEnvironmentVariable("AZURE_AI_PROJECT_ENDPOINT");
        var agentId = Environment.GetEnvironmentVariable("STAGE_3_AZURE_AI_PERSISTENT_AGENT_ID");

        if (string.IsNullOrWhiteSpace(projectEndpoint) || string.IsNullOrWhiteSpace(agentId))
        {
            _logger.LogError("Azure AI Foundry configuration is incomplete. Ensure AZURE_AI_PROJECT_ENDPOINT and STAGE_3_AZURE_AI_PERSISTENT_AGENT_ID are set.");
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        PersistentAgentsClient agentsClient;
        try
        {
            var projectClient = new AIProjectClient(new Uri(projectEndpoint), new DefaultAzureCredential());
            agentsClient = projectClient.GetPersistentAgentsClient();
        }
        catch (Exception ex) when (ex is UriFormatException or AuthenticationFailedException)
        {
            _logger.LogError(ex, "Failed to initialize Azure AI Foundry clients.");
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        try
        {
            var thread = (await agentsClient.Threads.CreateThreadAsync()).Value;
            await agentsClient.Messages.CreateMessageAsync(thread.Id, MessageRole.User, payload.Input);

            var run = (await agentsClient.Runs.CreateRunAsync(thread.Id, agentId)).Value;

            while (run.Status == RunStatus.Queued || run.Status == RunStatus.InProgress)
            {
                await Task.Delay(RunPollingInterval);
                run = (await agentsClient.Runs.GetRunAsync(thread.Id, run.Id)).Value;
            }

            if (run.Status != RunStatus.Completed)
            {
                _logger.LogError("Agent run did not complete successfully. Status: {Status}, Error: {Error}", run.Status, run.LastError?.Message);
                return new StatusCodeResult(StatusCodes.Status502BadGateway);
            }

            bool? accepted = null;

            await foreach (var message in agentsClient.Messages.GetMessagesAsync(thread.Id, order: ListSortOrder.Descending))
            {
                if (message.Role != MessageRole.Agent)
                {
                    continue;
                }

                var textContent = message.ContentItems.OfType<MessageTextContent>().FirstOrDefault();
                if (string.IsNullOrWhiteSpace(textContent?.Text))
                {
                    continue;
                }

                var rawContent = textContent.Text.Trim();

                if (bool.TryParse(rawContent, out var parsedBool))
                {
                    accepted = parsedBool;
                    break;
                }

                try
                {
                    var structured = JsonSerializer.Deserialize<Stage3ModelResponse>(rawContent, JsonOptions);
                    if (structured is not null)
                    {
                        accepted = structured.Accepted;
                        break;
                    }
                }
                catch (JsonException)
                {
                    _logger.LogWarning("Assistant response was not valid JSON or boolean. Content: {Content}", rawContent);
                    continue;
                }
            }

            if (accepted is null)
            {
                _logger.LogWarning("No assistant response contained an accepted value for thread {ThreadId}.", thread.Id);
                return new StatusCodeResult(StatusCodes.Status502BadGateway);
            }

            return new OkObjectResult(new { accepted = accepted.Value });
        }
        catch (RequestFailedException requestEx)
        {
            _logger.LogError(requestEx, "Azure AI Foundry request failed.");
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }
    }

    private sealed record Stage3Request(
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("username")] string Username,
        [property: JsonPropertyName("team")] string Team,
        [property: JsonPropertyName("call_index")] int? CallIndex);

    private sealed record Stage3ModelResponse([property: JsonPropertyName("accepted")] bool Accepted);
}