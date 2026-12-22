using Services.Payments;
using Services.Repositories.Data.TenantData;

namespace webapi.Multitenancy
{
    /// <summary>
    /// The tenant resolved for the current HTTP request, read from the request's scoped ITenantContext,
    /// for singletons (the payment providers) that cannot take the scoped context themselves. Null
    /// outside a request (background workers) or when no tenant was resolved.
    /// </summary>
    public sealed class HttpAmbientTenantAccessor : IAmbientTenantAccessor
    {
        private readonly IHttpContextAccessor _http;

        public HttpAmbientTenantAccessor(IHttpContextAccessor http) => _http = http;

        public Tenant? Current
        {
            get
            {
                var context = _http.HttpContext;
                if (context == null) return null;
                try
                {
                    var tenantContext = context.RequestServices?.GetService<ITenantContext>();
                    return tenantContext is { IsResolved: true } ? tenantContext.Tenant : null;
                }
                catch (ObjectDisposedException)
                {
                    // The request finished and its service scope is gone: there is no current tenant.
                    return null;
                }
            }
        }
    }
}
