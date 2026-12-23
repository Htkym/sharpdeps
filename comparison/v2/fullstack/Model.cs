using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using System.Text.Json.Serialization;

namespace Smoke;

[JsonDerivedType(typeof(Display), "screen")]
public abstract class Asset;
public sealed class Display : Asset { public int Id { get; set; } }
public sealed class Store : DbContext { public DbSet<Display> Displays { get; set; } = null!; }
public sealed class Mapping : IEntityTypeConfiguration<Display>
{
    public void Configure(EntityTypeBuilder<Display> builder) => builder.HasKey(x => x.Id);
}
public interface IDashboard { Task<int> Count(); }
public sealed class DashboardController : IDashboard
{
    public Task<int> Count() => Task.FromResult(1);
}
public interface IRepository<T> { }
public sealed class Repository<T> : IRepository<T> { }
public class Settings { [System.ComponentModel.DataAnnotations.Required] public string Url { get; set; } = ""; }
[OptionsValidator]
public partial class Validator : IValidateOptions<Settings> { }
public class Consumer(IOptionsMonitor<Settings> settings) { public string Read() => settings.CurrentValue.Url; }
public sealed class DashboardApi(HttpClient http)
{
    public Task<HttpResponseMessage> Get(int id) => http.GetAsync($"displays/{id}");
}
public static class ApiRoutes
{
    public const string Prefix = "/api/";
}
public static class Startup
{
    public static void AddScreens(this IServiceCollection services, IConfiguration cfg)
    {
        services.AddScoped<IDashboard>(p => p.GetRequiredService<DashboardController>());
        services.AddScoped(typeof(IRepository<>), typeof(Repository<>));
        services.Configure<Settings>(cfg.GetSection("Dashboard:Screen"));
        services.AddOptions<Settings>().BindConfiguration("Dashboard:Page");
        services.AddHttpClient<DashboardApi>(c => c.BaseAddress = new Uri("https://example.test" + ApiRoutes.Prefix));
    }
    public static void Configure(IServiceCollection services, IConfiguration cfg, IEndpointRouteBuilder app)
    {
        services.AddScreens(cfg);
        app.MapGet(ApiRoutes.Prefix + "displays/{id:int}", (Store store) => store.Displays.Count());
        app.MapHub<Updates>("/updates");
    }
}
public interface INotifications { Task Changed(); }
public sealed class Updates : Hub<INotifications>
{
    public Task Save() => Clients.All.Changed();
}
public sealed class Listener(HubConnection hub)
{
    public void Start()
    {
        hub.On("Changed", () => { });
        _ = hub.InvokeAsync("Save");
    }
}
