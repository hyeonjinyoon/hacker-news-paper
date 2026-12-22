using Microsoft.Playwright;

namespace HnPaper.Web.Services;

/// <summary>
/// 설치된 Google Chrome을 쓰므로 브라우저를 따로 내려받지 않는다. 처음 필요할 때 띄우고, 한 번에 한 페이지씩 연다.
/// </summary>
public sealed class BrowserFetcher : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1);
    private readonly PublicOnlyProxy _proxy = new();
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _unavailable;

    /// <summary>브라우저로 다시 연 원문 수</summary>
    public int Opened { get; private set; }

    /// <returns>최종 주소(리다이렉트 뒤)와 HTML. 브라우저를 띄우지 못했거나 페이지를 열지 못하면 null.</returns>
    public async Task<(Uri Url, string Html)?> FetchHtmlAsync(Uri uri, CancellationToken ct)
    {
        (Uri, string)? result = null;
        await OpenAsync(uri, async (page, _) => result = (new Uri(page.Url), await page.ContentAsync()), ct);
        return result;
    }

    public async Task<byte[]?> FetchBytesAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        byte[]? result = null;
        await OpenAsync(uri, async (_, response) =>
        {
            if (response is { Ok: true } && await response.BodyAsync() is { } body && body.Length <= maxBytes)
                result = body;
        }, ct, countAsSource: false);
        return result;
    }

    public async Task<PageText?> ReadTextAsync(Uri uri, IReadOnlyList<string> clicks, int maxChars, CancellationToken ct)
    {
        PageText? result = null;
        await OpenAsync(uri, async (page, response) =>
        {
            await SettleAsync(page);
            var clicked = 0;
            while (clicked < clicks.Count && await ClickAsync(page, clicks[clicked]))
                clicked++;
            if (clicked > 0)
                await SettleAsync(page);
            var text = await page.EvaluateAsync<string>(ReadableTextScript);
            var controls = await page.EvaluateAsync<string[]>(ControlsScript);
            result = new PageText(new Uri(page.Url), response?.Status, await page.TitleAsync(),
                text.Length > maxChars ? text[..maxChars] : text, text.Length > maxChars, controls, clicked);
        }, ct);
        return result;
    }

    private const string ReadableTextScript =
        "() => (document.querySelector('article') || document.querySelector('main') || document.body).innerText";

    private static async Task SettleAsync(IPage page)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        string? last = null;
        while (true)
        {
            try
            {
                var text = await page.EvaluateAsync<string>(ReadableTextScript);
                if (text == last && text.Trim().Length >= 200)
                    return;
                last = text;
            }
            catch (PlaywrightException)
            {
                last = null;
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            }
            if (DateTime.UtcNow >= deadline)
                return;
            await page.WaitForTimeoutAsync(500);
        }
    }

    private static readonly AriaRole[] ClickableRoles =
        [AriaRole.Button, AriaRole.Link, AriaRole.Radio, AriaRole.Checkbox, AriaRole.Tab, AriaRole.Menuitem, AriaRole.Option];

    private const string ControlsScript = """
        () => {
          const selector = 'button, [role=button], [role=radio], [role=checkbox], [role=tab], [role=menuitem], [role=option], summary, a:not([href]), input[type=button], input[type=submit], input[type=radio], input[type=checkbox]';
          const seen = new Set(), names = [];
          for (const el of document.querySelectorAll(selector)) {
            const box = el.getBoundingClientRect();
            if (box.width === 0 || box.height === 0 || getComputedStyle(el).visibility === 'hidden' || el.closest('[aria-hidden=true]')) continue;
            const name = (el.getAttribute('aria-label') || el.innerText || el.value || el.title || '').replace(/\s+/g, ' ').trim();
            if (!name || seen.has(name)) continue;
            seen.add(name);
            names.push(name.slice(0, 120));
            if (names.length === 40) break;
          }
          return names;
        }
        """;

    private static async Task<bool> ClickAsync(IPage page, string name)
    {
        foreach (var exact in new[] { true, false })
        {
            var candidates = ClickableRoles.Select(role => page.GetByRole(role, new() { Name = name, Exact = exact }))
                .Append(page.GetByText(name, new() { Exact = exact }).Filter(new() { Visible = true }));
            foreach (var target in candidates)
            {
                if (await target.CountAsync() == 0)
                    continue;
                try
                {
                    await target.First.ClickAsync(new() { Timeout = 10_000 });
                }
                catch (PlaywrightException)
                {
                    return false;
                }
                // 책장 넘김 같은 화면 전환이 끝나고 다음 화면이 그려질 시간을 준다.
                await page.WaitForTimeoutAsync(1_000);
                await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
                return true;
            }
        }
        return false;
    }

    private async Task OpenAsync(Uri uri, Func<IPage, IResponse?, Task> read, CancellationToken ct, bool countAsSource = true)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!await PublicNetwork.IsPublicHostAsync(uri.DnsSafeHost, ct))
            {
                Console.Error.WriteLine($"Couldn't open in a browser: {uri} (not a public internet address)");
                return;
            }
            if (await LaunchAsync() is not { } browser)
                return;

            if (countAsSource)
                Opened++;
            // 글마다 새 컨텍스트(창)를 열어 쿠키가 다음 글로 넘어가지 않게 한다.
            await using var context = await browser.NewContextAsync();
            var page = await context.NewPageAsync();
            var response = await page.GotoAsync(uri.ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
            // 봇 확인 페이지가 스스로 넘어가고, 자바스크립트로 그리는 페이지가 내용을 채울 시간을 준다.
            await page.WaitForTimeoutAsync(2_000);
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            await read(page, response);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Couldn't open in a browser: {uri} ({e.GetType().Name}: {e.Message.Split('\n')[0]})");
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IBrowser?> LaunchAsync()
    {
        if (_browser is not null || _unavailable)
            return _browser;
        try
        {
            _playwright = await Playwright.CreateAsync();
            _browser = await _playwright.Chromium.LaunchAsync(new()
            {
                Channel = "chrome",
                Headless = false,
                Args = ["--mute-audio"],
                Proxy = new() { Server = _proxy.Server, Bypass = "<-loopback>" },
            });
        }
        catch (Exception e)
        {
            _unavailable = true;
            Console.Error.WriteLine($"Couldn't start the browser: {e.Message.Split('\n')[0]}");
        }
        return _browser;
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
            await _browser.CloseAsync();
        _playwright?.Dispose();
        _proxy.Dispose();
        _lock.Dispose();
    }
}

public sealed record PageText(Uri Url, int? Status, string Title, string Text, bool Truncated, IReadOnlyList<string> Controls, int Clicked);
