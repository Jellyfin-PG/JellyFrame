using System.Collections.Generic;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyFrame.Runtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyFrame.Controllers
{
    [ApiController]
    [Authorize(Policy = "RequiresElevation")]
    [Route("JellyFrame/automations")]
    public class AutomationsController : ControllerBase
    {
        [HttpPost("{id}/run")]
        public async Task<IActionResult> RunNow(string id)
        {
            var loader = Plugin.Instance?.ModLoader;
            if (loader == null)
                return StatusCode(503, new { error = "ServerModLoader not initialized" });

            var (ok, message) = await loader.RunAutomationNowAsync(id, "manual");
            if (!ok)
                return BadRequest(new { ok = false, message });

            return Ok(new { ok = true, message });
        }

        [HttpPost("preview")]
        public IActionResult PreviewScript([FromBody] AutomationEntry entry)
        {
            if (entry == null)
                return BadRequest(new { error = "Invalid automation payload" });

            var code = AutomationCompiler.CompileVisualToJs(entry);
            return Ok(new { code });
        }

        [HttpGet("history")]
        public IActionResult GetHistory()
        {
            return Ok(new
            {
                entries = AutomationHistory.GetAll(),
                latest = AutomationHistory.GetLatestByAutomation()
            });
        }

        [HttpDelete("history")]
        public IActionResult ClearHistory()
        {
            AutomationHistory.Clear();
            return Ok(new { ok = true });
        }

        [HttpGet("status")]
        public IActionResult GetStatus()
        {
            var loader = Plugin.Instance?.ModLoader;
            if (loader == null)
                return Ok(new { automations = new List<ModHealthSnapshot>() });

            return Ok(new { automations = loader.GetAutomationHealthSnapshots() });
        }
    }
}
