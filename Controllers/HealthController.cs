using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using QuasarBridge.Options;
using QuasarBridge.Services;

namespace QuasarBridge.Controllers;

[ApiController]
[Route("healthz")]
public class HealthController(SystemHealthProbe probe) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct) => Ok(await probe.SnapshotAsync(ct));
}
