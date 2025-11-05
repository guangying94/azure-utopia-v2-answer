using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Utopia.Function;

public class healthz
{
    private readonly ILogger<healthz> _logger;

    public healthz(ILogger<healthz> logger)
    {
        _logger = logger;
    }

    [Function("healthz")]
    public IActionResult Run([HttpTrigger(AuthorizationLevel.Anonymous, "get")] HttpRequest req)
    {
        _logger.LogInformation("Health check requested.");
        return new OkObjectResult(new { status = "Healthy" });
    }
}