using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace PluginBuilder.Controllers;

[AllowAnonymous]
[IgnoreAntiforgeryToken]
public class UIErrorController : Controller
{
    public const string ErrorDetailsKey = "ERROR_DETAILS";
    internal static readonly object RenderHtmlKey = new();
    private static readonly HashSet<int> SpecialPages = new() { 403, 404, 406, 417, 429, 500, 502 };

    [Route("/errors/{statusCode:int:range(400,599)}")]
    public IActionResult Handle()
    {
        // Avoid model binding: error re-execution can carry a malformed form body.
        var statusCode = Convert.ToInt32(RouteData.Values["statusCode"], CultureInfo.InvariantCulture);

        if (HttpContext.Items.ContainsKey(RenderHtmlKey) ||
            Request.Headers.Accept.Any(v => v?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true))
        {
            Response.StatusCode = statusCode;

            if (SpecialPages.Contains(statusCode))
                return View(statusCode.ToString());

            return View("Handle", statusCode);
        }

        // Keep non-HTML responses bodyless to match BTCPay's status-only contract.
        return StatusCode(statusCode);
    }
}
