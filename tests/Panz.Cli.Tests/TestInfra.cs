using System.Net;
using System.Text;

namespace Panz.Cli.Tests;

/// <summary>极简单测基建：没有 xunit/MSTest 依赖（离线、AOT 友好）。失败即记录下来，最后统一报。</summary>
internal static class T
{
    public static int Passed;
    public static readonly List<string> Failures = [];

    public static void Check(bool condition, string name)
    {
        if (condition) { Passed++; return; }
        Failures.Add(name);
    }

    public static void Eq<T>(T expected, T actual, string name)
        => Check(EqualityComparer<T>.Default.Equals(expected, actual),
            $"{name}（期望 {expected}，实际 {actual}）");

    public static void Contains(string needle, string? haystack, string name)
        => Check(haystack is not null && haystack.Contains(needle, StringComparison.Ordinal),
            $"{name}（找不到「{needle}」，实际：{haystack ?? "<null>"}）");

    public static void NotContains(string needle, string? haystack, string name)
        => Check(haystack is null || !haystack.Contains(needle, StringComparison.Ordinal),
            $"{name}（不该出现「{needle}」）");

    public static async Task RunAsync(string name, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Failures.Add($"{name}：异常 {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static Task Run(string name, Action body)
        => RunAsync(name, () => { body(); return Task.CompletedTask; });
}

/// <summary>假 HTTP 处理器：按请求路径路由，记录收到的请求（用来验请求头里的激活码）。</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    public readonly List<HttpRequestMessage> Requests = [];
    public Func<HttpRequestMessage, HttpResponseMessage> Responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(Responder(request));
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] bytes, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new ByteArrayContent(bytes) };

    public static HttpResponseMessage Error(HttpStatusCode status, string code, string message)
        => Json($"{{\"error\":{{\"code\":\"{code}\",\"message\":\"{message}\"}}}}", status);
}
