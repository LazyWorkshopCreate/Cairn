using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Cairn.Server.Projects;

public sealed class TrackingExceptionFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not TrackingException failure) return;
        var body = new Dictionary<string, object?> { ["error"] = failure.Error, ["message"] = failure.Message };
        if (failure.Field != null) body["field"] = failure.Field;
        if (failure.Details != null) body["details"] = failure.Details;
        context.Result = new ObjectResult(body) { StatusCode = failure.StatusCode };
        context.ExceptionHandled = true;
    }
}
