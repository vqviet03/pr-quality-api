using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrQuality.Execution;

internal static partial class PreviewDocument
{
    private static readonly string[] UrlAttributes = ["href", "src", "action", "formaction", "poster"];

    internal static string Scope(string html, string previewBase, string path, string bridge)
    {
        var document = new HtmlParser().ParseDocument(html);
        var head = document.Head!;
        foreach (var original in document.QuerySelectorAll("base")) original.Remove();
        foreach (var element in document.All)
        {
            foreach (var attribute in UrlAttributes)
                if (element.GetAttribute(attribute) is { } value && IsRootPath(value, previewBase))
                    element.SetAttribute(attribute, previewBase + value.TrimStart('/'));
            if (element.GetAttribute("srcset") is { } set && !set.Contains("data:", StringComparison.OrdinalIgnoreCase))
                element.SetAttribute("srcset", string.Join(", ", set.Split(',').Select(candidate =>
                {
                    var value = candidate.TrimStart();
                    return IsRootPath(value, previewBase) ? previewBase + value.TrimStart('/') : value;
                })));
        }

        var baseElement = document.CreateElement("base");
        var slash = path.LastIndexOf('/');
        baseElement.SetAttribute("href", slash < 0 ? previewBase : previewBase + path[..(slash + 1)]);
        var script = document.CreateElement("script");
        // Turbopack identifies loaded chunks by their attribute URL and exposes a base-path override.
        var nextChunk = document.QuerySelectorAll("script[src]").Select(s => s.GetAttribute("src")!)
            .FirstOrDefault(src => src.StartsWith(previewBase, StringComparison.Ordinal) && src.Contains("/_next/static/chunks/", StringComparison.Ordinal));
        if (nextChunk is not null)
            foreach (var flight in document.QuerySelectorAll("script:not([src])").Where(s => s.TextContent.Contains("self.__next_f", StringComparison.Ordinal)))
                flight.TextContent = ScopeNextFlight(flight.TextContent, previewBase);
        const string nextDirectory = "/_next/";
        var turbo = nextChunk is null ? "" :
            $"globalThis.TURBOPACK_CHUNK_BASE_PATH = {JsonSerializer.Serialize(nextChunk[..(nextChunk.IndexOf(nextDirectory, StringComparison.Ordinal) + nextDirectory.Length)])};\n";
        script.TextContent = turbo + bridge;
        head.Prepend(baseElement, script);
        return "<!doctype html>" + document.DocumentElement.OuterHtml;
    }

    [GeneratedRegex("(?<=\")/(?:[a-zA-Z0-9_.-]+/)*_next/static/(?:chunks|media)/")]
    private static partial Regex FlightAsset();

    internal static string ScopeNextFlight(string source, string previewBase) =>
        FlightAsset().Replace(source, match => IsRootPath(match.Value, previewBase) ? previewBase + match.Value[1..] : match.Value);

    private static bool IsRootPath(string value, string previewBase) =>
        value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal) && !value.Contains('\\') &&
        !value.StartsWith(previewBase, StringComparison.Ordinal);

    internal const string BrowserBridge = """
        (() => {
          const scope = PREVIEW_BASE;
          const scoped = (value) => {
            const address = value instanceof URL ? value.href : value;
            if (typeof address !== 'string') return value;
            const sameOrigin = address.startsWith(location.origin + '/');
            const path = sameOrigin ? address.slice(location.origin.length) : address;
            return /^\/(?![\/\\])/.test(path) && !path.includes('\\') && !path.startsWith(scope)
              ? (sameOrigin ? location.origin : '') + scope + path.slice(1) : value;
          };
          const attribute = new Set(['href', 'src', 'action', 'formaction', 'poster']);
          const setAttribute = Element.prototype.setAttribute;
          Element.prototype.setAttribute = function (name, value) {
            return setAttribute.call(this, name, attribute.has(name.toLowerCase()) ? scoped(value) : value);
          };
          for (const [type, name] of [[HTMLScriptElement, 'src'], [HTMLLinkElement, 'href'], [HTMLImageElement, 'src'],
            [HTMLAnchorElement, 'href'], [HTMLFormElement, 'action'], [HTMLSourceElement, 'src']]) {
            const descriptor = Object.getOwnPropertyDescriptor(type.prototype, name);
            if (descriptor?.set && descriptor.configurable) Object.defineProperty(type.prototype, name, {
              ...descriptor, set(value) { descriptor.set.call(this, scoped(value)); }
            });
          }
          const fetch = window.fetch;
          window.fetch = (input, options) => fetch.call(window, scoped(input), options);
          const open = XMLHttpRequest.prototype.open;
          XMLHttpRequest.prototype.open = function (method, url, ...rest) { return open.call(this, method, scoped(url), ...rest); };
          for (const name of ['pushState', 'replaceState']) {
            const update = history[name];
            history[name] = function (state, title, url) { return update.call(this, state, title, scoped(url)); };
          }
          for (const name of ['localStorage', 'sessionStorage']) {
            try { void window[name].length; } catch {
              // Opaque iframe origins cannot use the browser's real storage. Keep test values in this document only.
              const values = new Map();
              Object.defineProperty(window, name, { configurable: true, value: {
                get length() { return values.size; },
                key(index) { return [...values.keys()][index] ?? null; },
                getItem(key) { return values.get(String(key)) ?? null; },
                setItem(key, value) { values.set(String(key), String(value)); },
                removeItem(key) { values.delete(String(key)); },
                clear() { values.clear(); }
              } });
            }
          }
          try { void document.cookie; } catch {
            const cookies = new Map();
            Object.defineProperty(document, 'cookie', {
              configurable: true,
              get: () => [...cookies.values()].join('; '),
              set(value) {
                const [pair, ...attributes] = String(value).split(';');
                const equals = pair.indexOf('=');
                if (equals < 1) return;
                const key = pair.slice(0, equals).trim();
                const expired = attributes.some((attribute) => {
                  const [name, rest] = attribute.trim().split(/=(.*)/s);
                  return (name.toLowerCase() === 'max-age' && Number(rest) <= 0) ||
                    (name.toLowerCase() === 'expires' && Date.parse(rest) <= Date.now());
                });
                if (expired) cookies.delete(key);
                else cookies.set(key, pair.trim());
              }
            });
          }
        })();
        """;
}
