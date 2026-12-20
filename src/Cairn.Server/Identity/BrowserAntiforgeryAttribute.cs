using Microsoft.AspNetCore.Mvc;

namespace Cairn.Server.Identity;

internal sealed class BrowserAntiforgeryAttribute : ServiceFilterAttribute
{
    public BrowserAntiforgeryAttribute() : base(typeof(BrowserAntiforgeryFilter)) { }
}
