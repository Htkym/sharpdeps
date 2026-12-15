using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace Demo;

public sealed class DisplayHub : Hub;

public static class Endpoints
{
    public static void ConfigureDrafts(IServiceCollection services, IEndpointRouteBuilder app)
    {
        services.AddScoped<IDraftService, BrowserDraftService>();
        app.MapGroup("/api").MapPost("/drafts",
            (string text, IHubContext<DisplayHub> hub) => hub.Clients.All.SendAsync("saved", text));
        app.MapHub<DisplayHub>("/display");
    }
}
