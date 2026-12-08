using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace EmbedCreator;

internal class Program
{
    static async Task Main(string[] args)
    {
        const string BaseUrl = "http://localhost:5173/";

        // Adjust paths to match your project layout
        string baseDir = AppContext.BaseDirectory;
        string elementsPath = Path.Combine(baseDir, "elements.json");
        string templatePath = Path.Combine(baseDir, "template.html");
        string outputDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "AutoGen", "Embeds"));

        const int BaseWidth = 896;
        const int BaseHeight = 500;
        const int WeaponWidth = 550;
        const int WeaponHeight = 500;
        const float DeviceScaleFactor = 1.5f;

        const string OverflowSelector = ".item-view";
        const int PaddingPx = 16;
        const int MaxViewportWidth = 4096;
        const int MaxViewportHeight = 4096;

        TypeConfig GetTypeConfig(string type) => type switch
        {
            "Ship" or "Station" => new TypeConfig(
                Width: BaseWidth,
                Height: BaseHeight,
                ExtraParams: "",
                FormatTitle: view =>
                {
                    string name = FirstNonEmpty(
                        view.GetProp("skin", "hullName"),
                        view.GetProp("csv", "name"),
                        view.GetProp("ship", "hullName")
                    );
                    string designation = FirstNonEmpty(
                        view.GetProp("skin", "hullDesignation"),
                        view.GetProp("csv", "designation")
                    );
                    return $"{name}-class {designation}";
                }
            ),
            "Weapon" => new TypeConfig(
                Width: WeaponWidth,
                Height: WeaponHeight,
                ExtraParams: $"&w={WeaponWidth}",
                FormatTitle: view => FirstNonEmpty(view.GetProp("csv", "name"))
            ),
            _ => new TypeConfig(
                Width: BaseWidth,
                Height: BaseHeight,
                ExtraParams: "",
                FormatTitle: view => FirstNonEmpty(
                    view.GetProp("csv", "name"),
                    view.GetProp("ship", "hullName"),
                    view.GetProp("skin", "hullName")
                )
            )
        };

        static string FirstNonEmpty(params string?[] vals) =>
            vals.FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "Unknown";
        string InfoToUrl(EmbedItem el)
        {
            var cfg = GetTypeConfig(el.Type);
            string query = $"?viewonly&noDescription&noShareButton{cfg.ExtraParams}";
            string pathPart = string.Join("/", "StarsectorHTMLEmbeds", "AutoGen", "Embeds", el.ModID, el.Type, el.Id);
            return BaseUrl.TrimEnd('/') + "/" + pathPart + query;
        }

        string InfoToPath(EmbedItem el) =>
            Path.Combine(outputDir, el.ModID, el.Type, el.Id);

        static string TruncateSmart(string? text, int max = 150)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            if (text.Length <= max)
                return text;

            string[] boundaries = [". ", "! ", "? ", ".\n", ", ", " "];
            int cut = -1;
            foreach (string b in boundaries)
            {
                cut = text.LastIndexOf(b, Math.Min(max, text.Length - 1), StringComparison.Ordinal);
                if (cut != -1)
                    break;
            }

            if (cut == -1)
                cut = Math.Min(max, text.Length - 1);

            return text[..(cut + 1)].TrimEnd() + "…";
        }

        static string EscapeHtmlAttr(string? value) =>
            WebUtility.HtmlEncode(value ?? "").Replace("'", "&#39;");

        string rawTemplate = File.ReadAllText(templatePath).Replace("\r\n", "\r\n\t");

        string RenderEmbedMeta(Dictionary<string, string?> parameters)
        {
            return Regex.Replace(rawTemplate, @"\{([A-Z0-9_]+)\}", match =>
            {
                string key = match.Groups[1].Value;
                if (!parameters.TryGetValue(key, out string? val) || val is null)
                    return match.Value;
                return EscapeHtmlAttr(val);
            });
        }

        var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void EnsureDir(string dirPath)
        {
            if (createdDirs.Add(dirPath))
                Directory.CreateDirectory(dirPath);
        }

        // Load elements.json
        string elementsJson = File.ReadAllText(elementsPath);
        var elements = JsonSerializer.Deserialize<List<EmbedItem>>(elementsJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? [];

        EnsureDir(outputDir);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Firefox.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
        });

        var page = await browser.NewPageAsync(new BrowserNewPageOptions
        {
            ViewportSize = new ViewportSize { Width = BaseWidth, Height = BaseHeight },
            DeviceScaleFactor = DeviceScaleFactor
        });

        Console.WriteLine($"Generating {elements.Count} images using template:\n\n{rawTemplate}\n\n");

        int currentWidth = BaseWidth;
        int currentHeight = BaseHeight;

        for (int i = 0; i < elements.Count; i++)
        {
            var el = elements[i];
            string baseFilePath = InfoToPath(el);
            string imgPath = $"{baseFilePath}.jpeg";
            string htmlPath = $"{baseFilePath}.html";

            bool imgExists = File.Exists(imgPath);
            bool htmlExists = File.Exists(htmlPath);

            if (imgExists && htmlExists)
            {
                Console.WriteLine($"-> [{i + 1}/{elements.Count}] - {el.Id} already exists… Skipping…");
                continue;
            }

            var cfg = GetTypeConfig(el.Type);
            string url = InfoToUrl(el);

            await page.GotoAsync(url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = 60_000
            });

            await page.WaitForFunctionAsync("() => window.dataReady === true", null, new PageWaitForFunctionOptions
            {
                Timeout = 30_000
            });

            Console.WriteLine($"-> [{i + 1}/{elements.Count}] - {el.Id}…");

            var viewElement = await page.EvaluateAsync<JsonElement?>(@"() => {
                const v = window.lastView;
                if (!v) return null;
            
                function clean(val, seen = new WeakSet()) {
                    if (val === null || val === undefined) return null;
                    if (typeof val === 'number') return Number.isFinite(val) ? val : null;
                    if (typeof val === 'string' || typeof val === 'boolean') return val;
                    if (typeof val !== 'object') return null;
                    if (seen.has(val)) return null;
                    seen.add(val);
            
                    if (Array.isArray(val)) return val.map(x => clean(x, seen));
            
                    const out = {};
                    for (const [k, propVal] of Object.entries(val)) {
                        out[k] = clean(propVal, seen);
                    }
                    return out;
                }
            
                return clean(v);
            }");
            if (viewElement is null || viewElement.Value.ValueKind == JsonValueKind.Undefined || viewElement.Value.ValueKind == JsonValueKind.Null)
            {
                throw new InvalidOperationException(
                    $"window.lastView was undefined for {el.Id} (modID: {el.ModID}, type: {el.Type}, url: {url})"
                );
            }

            var view = viewElement.Value;
            string title = cfg.FormatTitle(view);
            string color = view.GetProp("designColor") ?? "#000000";

            string descSource = view.TryGetProperty("description", out var descEl)
                ? FirstNonEmpty(
                    descEl.ValueKind == JsonValueKind.Object && descEl.TryGetProperty("text1", out var t1) && t1.ValueKind == JsonValueKind.String ? t1.GetString() : null,
                    descEl.ValueKind == JsonValueKind.Array && descEl.GetArrayLength() > 0 && descEl[0].ValueKind == JsonValueKind.String ? descEl[0].GetString() : null
                  )
                : "";
            string description = TruncateSmart(descSource);

            if (currentWidth != cfg.Width || currentHeight != cfg.Height)
            {
                await page.SetViewportSizeAsync(cfg.Width, cfg.Height);
                currentWidth = cfg.Width;
                currentHeight = cfg.Height;
            }

            if (!imgExists)
            {
                await page.EvaluateAsync(@"() => {
                    const imgs = Array.from(document.querySelectorAll('.must-load'));
                    if (imgs.length === 0) return Promise.resolve();
                    return Promise.all(
                        imgs.map((img) => img.complete
                            ? Promise.resolve()
                            : new Promise((resolve) => {
                                img.addEventListener('load', resolve, { once: true });
                                img.addEventListener('error', resolve, { once: true });
                            }))
                    );
                }");
            }

            var overflow = await page.EvaluateAsync<OverflowResult>(@"([selector]) => {
                const div = document.querySelector(selector);
                if (!div) return { found: false, extraWidth: 0, extraHeight: 0 };

                const rect = div.getBoundingClientRect();
                const extraWidth = rect.right - window.innerWidth;
                const extraHeight = rect.bottom - window.innerHeight;

                return {
                    found: true,
                    extraWidth: extraWidth > 1 ? Math.ceil(extraWidth) : 0,
                    extraHeight: extraHeight > 1 ? Math.ceil(extraHeight) : 0,
                };
            }", new[] { OverflowSelector });

            int finalWidth = Math.Min(
                MaxViewportWidth,
                cfg.Width + (overflow.ExtraWidth > 0 ? (int)overflow.ExtraWidth + PaddingPx : 0)
            );
            int finalHeight = Math.Min(
                MaxViewportHeight,
                cfg.Height + (overflow.ExtraHeight > 0 ? (int)overflow.ExtraHeight + PaddingPx : 0)
            );

            if (!imgExists)
            {
                if (overflow.Found && (overflow.ExtraWidth > 0 || overflow.ExtraHeight > 0))
                {
                    await page.SetViewportSizeAsync(finalWidth, finalHeight);
                    currentWidth = finalWidth;
                    currentHeight = finalHeight;

                    await page.EvaluateAsync("() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r)))");
                }

                Console.WriteLine("\t\t\ttaking screenshot…");
                byte[] screenshot = await page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Type = ScreenshotType.Jpeg,
                    Quality = 90
                });

                Console.WriteLine("\t\t\twriting screenshot to file…");
                EnsureDir(Path.GetDirectoryName(imgPath)!);
                await File.WriteAllBytesAsync(imgPath, screenshot);
            }

            if (!htmlExists)
            {
                Console.WriteLine("\t\t\twriting html to file …");
                int scaledWidth = (int)Math.Round(finalWidth * DeviceScaleFactor);
                int scaledHeight = (int)Math.Round(finalHeight * DeviceScaleFactor);

                string parsedContents = RenderEmbedMeta(new Dictionary<string, string?>
                {
                    ["TITLE"] = title,
                    ["MOD_ID"] = el.ModID,
                    ["TYPE"] = el.Type,
                    ["ID"] = el.Id,
                    ["IMAGE_WIDTH"] = scaledWidth.ToString(),
                    ["IMAGE_HEIGHT"] = scaledHeight.ToString(),
                    ["IMAGE_ALT"] = title,
                    ["DESCRIPTION"] = description,
                    ["COLOR"] = color,
                });

                EnsureDir(Path.GetDirectoryName(htmlPath)!);
                await File.WriteAllTextAsync(htmlPath, parsedContents, System.Text.Encoding.UTF8);
            }
        }

        Console.WriteLine("done");
    }
}
record EmbedItem(string ModID, string Type, string Id);

record TypeConfig(int Width, int Height, string ExtraParams, Func<JsonElement, string> FormatTitle);

class OverflowResult
{
    public bool Found { get; set; }
    public double ExtraWidth { get; set; }
    public double ExtraHeight { get; set; }
}
static class JsonElementExtensions
{
    public static string? GetProp(this JsonElement obj, string prop1, string? prop2 = null)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;

        if (!obj.TryGetProperty(prop1, out var current))
            return null;

        if (prop2 is not null)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(prop2, out current))
                return null;
        }

        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }
}