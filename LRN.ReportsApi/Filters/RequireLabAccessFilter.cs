using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using LRN.ReportsApi.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace LRN.ReportsApi.Filters;

/// <summary>
/// Exempts an action or controller from <see cref="RequireLabAccessFilter"/>. Only for an endpoint
/// where a lab id is not a scope for reading that lab's data, and something else restricts the caller.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class SkipLabAccessCheckAttribute : Attribute
{
}

/// <summary>
/// HIPAA checklist API-04: refuses any request on a PHI route that names a lab the caller may not use.
///
/// <para>
/// Registered globally and scoped by route (<see cref="ApiAccessPolicy.PhiPathPrefixes"/>), so an
/// endpoint added tomorrow is covered on the day it is written. Lab ids are read from the route,
/// the query string and bound body models - most POSTs here carry the lab inside a JSON object.
/// Controllers keep their own, more specific checks (AR Workbench role, escalation scope); this is
/// the floor beneath them.
/// </para>
/// <para>
/// The lab ids it saw are left in <see cref="HttpContext.Items"/> under <see cref="LabIdsItemKey"/>
/// for the PHI access audit.
/// </para>
/// </summary>
public sealed class RequireLabAccessFilter : IAsyncActionFilter
{
    public const string LabIdsItemKey = "LRN.PhiAudit.LabIds";

    private static readonly string[] LabIdKeys = { "labId", "lab_id" };

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> LabPropertyCache = new();

    private readonly ILabAccess _labAccess;
    private readonly ILogger<RequireLabAccessFilter> _logger;

    public RequireLabAccessFilter(ILabAccess labAccess, ILogger<RequireLabAccessFilter> logger)
    {
        _labAccess = labAccess;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;

        if (!ApiAccessPolicy.IsPhiPath(http.Request.Path) || Skipped(context))
        {
            await next();
            return;
        }

        // Unauthenticated requests are the authentication layer's to refuse (401, not 403).
        if (http.User?.Identity?.IsAuthenticated != true)
        {
            await next();
            return;
        }

        var labIds = CollectLabIds(context).Distinct().ToList();
        http.Items[LabIdsItemKey] = labIds;

        foreach (var labId in labIds)
        {
            if (await _labAccess.CanAccessAsync(http.User, labId, http.RequestAborted)) continue;

            _logger.LogWarning(
                "Lab access denied. User={User} LabId={LabId} Method={Method} Path={Path}",
                LabAccess.UserName(http.User) ?? "(unknown)", labId, http.Request.Method, http.Request.Path.Value);

            context.Result = new ObjectResult(new { message = LabAccess.DeniedMessage })
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
            return;
        }

        await next();
    }

    private static bool Skipped(ActionExecutingContext context) =>
        context.ActionDescriptor.EndpointMetadata.OfType<SkipLabAccessCheckAttribute>().Any();

    /// <summary>Every positive lab id the request carries, wherever it carries it.</summary>
    public static IEnumerable<int> CollectLabIds(ActionExecutingContext context)
    {
        foreach (var (name, value) in context.ActionArguments)
        {
            if (value is null) continue;

            switch (value)
            {
                case int id when Matches(name):
                    if (id > 0) yield return id;
                    continue;
                case long l when Matches(name):
                    if (l is > 0 and <= int.MaxValue) yield return (int)l;
                    continue;
                case string s when Matches(name):
                    if (int.TryParse(s, out var parsed) && parsed > 0) yield return parsed;
                    continue;
                case string:
                    continue;
            }

            if (value.GetType().IsClass)
                foreach (var found in FromModel(value)) yield return found;
        }

        var request = context.HttpContext.Request;
        foreach (var key in LabIdKeys)
        {
            foreach (var routeKey in context.RouteData.Values.Keys.Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
                if (int.TryParse(context.RouteData.Values[routeKey]?.ToString(), out var routeId) && routeId > 0)
                    yield return routeId;

            foreach (var queryKey in request.Query.Keys.Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
                foreach (var v in request.Query[queryKey])
                    if (int.TryParse(v, out var queryId) && queryId > 0) yield return queryId;
        }
    }

    private static IEnumerable<int> FromModel(object model)
    {
        // A list of models (bulk operations) is searched element by element. One level only:
        // every request shape here is flat, and recursing risks walking an object graph per call.
        if (model is IEnumerable enumerable and not string)
        {
            foreach (var item in enumerable)
            {
                if (item is null || item is string || !item.GetType().IsClass) continue;
                foreach (var found in ReadLabProperties(item)) yield return found;
            }
            yield break;
        }

        foreach (var found in ReadLabProperties(model)) yield return found;
    }

    private static IEnumerable<int> ReadLabProperties(object model)
    {
        foreach (var property in LabPropertyCache.GetOrAdd(model.GetType(), LabProperties))
        {
            var id = property.GetValue(model) switch
            {
                int i => i,
                long l when l is > 0 and <= int.MaxValue => (int)l,
                string s when int.TryParse(s, out var parsed) => parsed,
                _ => 0
            };

            if (id > 0) yield return id;
        }
    }

    private static PropertyInfo[] LabProperties(Type type) => type
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && Matches(p.Name))
        .ToArray();

    private static bool Matches(string name) =>
        LabIdKeys.Any(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
}
