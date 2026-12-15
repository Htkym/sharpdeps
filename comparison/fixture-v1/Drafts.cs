using System.Net.Http.Json;

namespace Demo;

public interface IDraftService
{
    Task SaveAsync(string text);
}

public sealed class BrowserDraftService(HttpClient client) : IDraftService
{
    public Task SaveAsync(string text) => client.PostAsJsonAsync("/api/drafts", text);
}
