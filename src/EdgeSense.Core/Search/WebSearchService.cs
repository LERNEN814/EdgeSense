using EdgeSense.Core.Config;

namespace EdgeSense.Core.Search;

/// <summary>
/// Builds URL-encoded web search links for supported search engines.
/// </summary>
public static class WebSearchService
{
    public static string BuildSearchUrl(WebSearchEngine engine, string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);

        var encodedQuery = Uri.EscapeDataString(query.Trim());
        return engine switch
        {
            WebSearchEngine.Google => $"https://www.google.com/search?q={encodedQuery}",
            WebSearchEngine.Baidu => $"https://www.baidu.com/s?wd={encodedQuery}",
            _ => $"https://www.bing.com/search?q={encodedQuery}"
        };
    }
}
