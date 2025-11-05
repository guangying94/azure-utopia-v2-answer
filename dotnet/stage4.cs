using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Utopia.Function;

// Stage 4: Image Analysis using Azure OpenAI Vision-capable Model
// Prompt used in GitHub Copilot:
/*
prompt 1:
I am creating an API using Azure Functions. this function accept HTTP POST, with a body request as below:

{
"image_url": "https://example.com/media/utopia-scene.jpg",
"username": "luna_pilot",
"team": "team@example.com",
"call_index": 4
}

what this function does is that it will take the image_url, and uses chat completion of Azure OpenAI to analyze image. 
the image is an url, not base64 image. this API uses Azure OpenAI to analyze whether the image contains dangerous item for aviation. 
this API will response a json with a key 'safe', which contains a boolean. 
use microsoft.docs.mcp to get the sample code from microsoft learn documentation.

prompt 2:
for the api response, remove everything except "safe". then clean up the code for those not required for this API response
*/

public class stage4
{
    private readonly ILogger<stage4> _logger;
    private static readonly HttpClient HttpClient = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public stage4(ILogger<stage4> logger)
    {
        _logger = logger;
    }

    [Function("stage4")]
    public async Task<IActionResult> Run([HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req)
    {
        Stage4Request? payload;
        try
        {
            payload = await req.ReadFromJsonAsync<Stage4Request>(JsonOptions);
        }
        catch (JsonException jsonEx)
        {
            _logger.LogWarning(jsonEx, "Invalid JSON payload for stage4.");
            return new BadRequestObjectResult("Invalid JSON body.");
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.ImageUrl))
        {
            return new BadRequestObjectResult("Body must include image_url, username, team, and call_index.");
        }

        var endpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");
        var apiKey = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY");
        var deployment = Environment.GetEnvironmentVariable("AZURE_OPENAI_DEPLOYMENT") ?? "gpt-4.1";
        var apiVersion = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_VERSION") ?? "2024-12-01-preview";

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(deployment))
        {
            _logger.LogError("Azure OpenAI configuration is incomplete. Ensure AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_API_KEY, and AZURE_OPENAI_DEPLOYMENT are set.");
            return new StatusCodeResult(StatusCodes.Status500InternalServerError);
        }

        var normalizedEndpoint = endpoint.TrimEnd('/');
        var requestUri = $"{normalizedEndpoint}/openai/deployments/{deployment}/chat/completions?api-version={apiVersion}";

        var analysisPrompt = $"Analyze the submitted image for aviation safety. Respond with safe=true only when the picture contains no dangerous items, weapons, or suspicious aviation threats. Only response in JSON with a key 'safe'.";
        var userContext = $"Image submitted by {payload.Username} (team: {payload.Team}, call index: {payload.CallIndex}).";

        var chatBody = new
        {
            temperature = 0,
            max_tokens = 300,
            response_format = new { type = "json_object" },
            messages = new object[]
            {
                new { role = "system", content = analysisPrompt },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = $"{userContext} Determine if the image shows any dangerous aviation items." },
                        new { type = "image_url", image_url = new { url = payload.ImageUrl } }
                    }
                }
            }
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(JsonSerializer.Serialize(chatBody, JsonOptions), Encoding.UTF8, "application/json")
        };

        httpRequest.Headers.Add("api-key", apiKey);

        HttpResponseMessage openAiResponse;
        try
        {
            // External call kept in its own try/catch to isolate transient issues.
            openAiResponse = await HttpClient.SendAsync(httpRequest);
        }
        catch (HttpRequestException httpEx)
        {
            _logger.LogError(httpEx, "Failed to call Azure OpenAI endpoint.");
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        var rawResponse = await openAiResponse.Content.ReadAsStringAsync();
        if (!openAiResponse.IsSuccessStatusCode)
        {
            _logger.LogError("Azure OpenAI returned {Status}: {Body}", openAiResponse.StatusCode, rawResponse);
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        string? assistantContent;
        try
        {
            using var responseDocument = JsonDocument.Parse(rawResponse);
            assistantContent = responseDocument.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString();
        }
        catch (Exception parseEx) when (parseEx is JsonException or KeyNotFoundException or IndexOutOfRangeException)
        {
            _logger.LogError(parseEx, "Unexpected payload from Azure OpenAI: {Payload}", rawResponse);
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        if (string.IsNullOrWhiteSpace(assistantContent))
        {
            _logger.LogWarning("Azure OpenAI response did not contain content.");
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        Stage4ModelAssessment? assessment;
        try
        {
            assessment = JsonSerializer.Deserialize<Stage4ModelAssessment>(assistantContent, JsonOptions);
        }
        catch (JsonException jsonEx)
        {
            _logger.LogError(jsonEx, "Failed to deserialize model response: {Content}", assistantContent);
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        if (assessment is null)
        {
            _logger.LogWarning("Model assessment payload was null. Raw content: {Content}", assistantContent);
            return new StatusCodeResult(StatusCodes.Status502BadGateway);
        }

        return new OkObjectResult(new { safe = assessment.Safe });
    }

    private sealed record Stage4Request(
        [property: JsonPropertyName("image_url")] string ImageUrl,
        [property: JsonPropertyName("username")] string Username,
        [property: JsonPropertyName("team")] string Team,
        [property: JsonPropertyName("call_index")] int? CallIndex);

    private sealed record Stage4ModelAssessment([property: JsonPropertyName("safe")] bool Safe);
}