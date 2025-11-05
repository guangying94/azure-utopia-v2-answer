using System;
using System.Linq;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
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
i want to create an API using azure functions in stage2.cs. this API is expecting the following request:

{
"question": "What is the current weather?",
"username": "test_user",
"team": "test_user@utopia.com",
"call_index": 1
}

i want to extract the content from 'question'. then, the content will be used as the input for the agents i built in Azure ai foundry. 
the sample code to invoke the agent in Azure AI Foundry is in stage2-sample-code.txt. 
the question will be used as the message to the agent in azure ai foundry. 
finally, take the response from this agent, and package as a response back to this API, with only the key 'answer'. you can use micorosft.docs.mcp if needed.
*/

public class stage2
{
    private readonly ILogger<stage2> _logger;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };
    private static readonly TimeSpan RunPollingInterval = TimeSpan.FromMilliseconds(500);

    public stage2(ILogger<stage2> logger)
    {
        _logger = logger;
    }

    [Function("stage2")]
    public async Task<IActionResult> Run([HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req)
    {
        Stage2Request? payload;
        try
        {
            payload = await req.ReadFromJsonAsync<Stage2Request>(JsonOptions);
        }
        catch (JsonException jsonEx)
        {
            _logger.LogWarning(jsonEx, "Invalid JSON payload for stage2.");
            return new BadRequestObjectResult("Invalid JSON body.");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.Question))
        {
            return new BadRequestObjectResult("Body must include question, username, team, and call_index.");
        }

        var projectEndpoint = Environment.GetEnvironmentVariable("AZURE_AI_PROJECT_ENDPOINT");
        var agentId = Environment.GetEnvironmentVariable("STAGE_2_AZURE_AI_PERSISTENT_AGENT_ID");

        if (string.IsNullOrWhiteSpace(projectEndpoint) || string.IsNullOrWhiteSpace(agentId))
        {
            _logger.LogError("Azure AI Foundry configuration is incomplete. Ensure AZURE_AI_PROJECT_ENDPOINT and STAGE_2_AZURE_AI_PERSISTENT_AGENT_ID are set.");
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
            await agentsClient.Messages.CreateMessageAsync(thread.Id, MessageRole.User, payload.Question);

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

            string? answer = null;

            await foreach (var message in agentsClient.Messages.GetMessagesAsync(thread.Id, order: ListSortOrder.Descending))
            {
                if (message.Role != MessageRole.Agent)
                {
                    continue;
                }

                var textContent = message.ContentItems.OfType<MessageTextContent>().FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(textContent?.Text))
                {
                    answer = textContent.Text.Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(answer))
            {
                _logger.LogWarning("No assistant response returned for thread {ThreadId}.", thread.Id);
                return new StatusCodeResult(StatusCodes.Status502BadGateway);
            }

            return new OkObjectResult(new { answer });
        }
        catch (RequestFailedException requestEx)
        {
            _logger.LogError(requestEx, "Azure AI Foundry request failed.");
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }
    }

    private sealed record Stage2Request(
        [property: JsonPropertyName("question")] string Question,
        [property: JsonPropertyName("username")] string Username,
        [property: JsonPropertyName("team")] string Team,
        [property: JsonPropertyName("call_index")] int? CallIndex);
}