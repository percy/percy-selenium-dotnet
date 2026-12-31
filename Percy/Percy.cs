using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net.Http;
using System.Reflection;
using System.Diagnostics;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using OpenQA.Selenium;
using OpenQA.Selenium.Remote;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using Newtonsoft.Json.Linq;

namespace PercyIO.Selenium
{
    public static class Percy
    {
        public static readonly bool DEBUG =
            Environment.GetEnvironmentVariable("PERCY_LOGLEVEL") == "debug";
        public static readonly string CLI_API =
            Environment.GetEnvironmentVariable("PERCY_CLI_API") ?? "http://localhost:5338";
        
        public static readonly string RESPONSIVE_CAPTURE_SLEEP_TIME =
             Environment.GetEnvironmentVariable("RESPONSIVE_CAPTURE_SLEEP_TIME")
             ?? Environment.GetEnvironmentVariable("RESONSIVE_CAPTURE_SLEEP_TIME");
        public static readonly bool PERCY_RESPONSIVE_CAPTURE_RELOAD_PAGE =
            (Environment.GetEnvironmentVariable("PERCY_RESPONSIVE_CAPTURE_RELOAD_PAGE") ?? "")
                .Equals("true", StringComparison.OrdinalIgnoreCase);
        public static readonly bool PERCY_RESPONSIVE_CAPTURE_MIN_HEIGHT =
            (Environment.GetEnvironmentVariable("PERCY_RESPONSIVE_CAPTURE_MIN_HEIGHT") ?? "")
                .Equals("true", StringComparison.OrdinalIgnoreCase);
        public static readonly string CLIENT_INFO =
            typeof(Percy).Assembly.GetCustomAttribute<ClientInfoAttribute>().ClientInfo;
        
        public static readonly string ENVIRONMENT_INFO = Regex.Replace(
            Regex.Replace(RuntimeInformation.FrameworkDescription, @"\s+", "-"),
            @"-([\d\.]+).*$", "/$1").Trim().ToLower();

        public static readonly string ignoreElementKey = "ignore_region_selenium_elements";
        public static readonly string ignoreElementAltKey = "ignoreRegionSeleniumElements";
        public static readonly string considerElementKey = "consider_region_selenium_elements";
        public static readonly string considerElementAltKey = "considerRegionSeleniumElements";

        // Test-flippable mirrors of the env-derived flags above. These are
        // initialized to the *exact* env-derived values of the corresponding
        // public `static readonly` fields, so production runtime behavior is
        // identical. The SDK's internal read-sites use these mirrors instead of
        // the readonly originals; tests (Percy.Test, via InternalsVisibleTo) flip
        // them to exercise both the enabled and disabled branches without
        // mutating process environment variables.
        internal static bool DebugEnabled = DEBUG;
        internal static bool ResponsiveCaptureMinHeight = PERCY_RESPONSIVE_CAPTURE_MIN_HEIGHT;
        internal static bool ResponsiveCaptureReloadPage = PERCY_RESPONSIVE_CAPTURE_RELOAD_PAGE;
        internal static string ResponsiveCaptureSleepTime = RESPONSIVE_CAPTURE_SLEEP_TIME;

        // Seam for the minHeight string-parse step. Defaults to the real
        // int.TryParse-based logic (behavior-preserving). Tests can replace it to
        // drive the FormatException catch arm in ResolveConfiguredMinHeight, which
        // int.TryParse itself never triggers.
        internal static Func<string, int?> MinHeightParser = DefaultMinHeightParser;

        private static int? DefaultMinHeightParser(string value)
        {
            if (int.TryParse(value, out int parsedValue))
            {
                return parsedValue;
            }
            return null;
        }

        private static void Log<T>(T message, string lvl = "info")
        {
            string label = DebugEnabled ? "percy:dotnet" : "percy";
            string labeledMessage = $"[\u001b[35m{label}\u001b[39m] {message}";
            // Send log message to Percy CLI
            try
            {
                Dictionary<string, object> logPayload = new Dictionary<string, object> {
                    { "message", labeledMessage },
                    { "level", lvl }
                };
                Request("/percy/log", logPayload);
            }
            catch (Exception e)
            {
                if (DebugEnabled)
                    Console.WriteLine($"Sending log to CLI failed: {e.Message}");
            }
            finally
            {
                // Only log to console if lvl is not 'debug' or DEBUG is true
                if (lvl != "debug" || DebugEnabled)
                {
                    Console.WriteLine(labeledMessage);
                }
            }
        }

        private static readonly object _httpLock = new object();
        // volatile so the unlocked read in getHttpClient sees a fully-published
        // HttpClient (Timeout set) before the field reference becomes visible
        // to other threads on weak memory models (e.g. ARM).
        private static volatile HttpClient? _http;

        private static string? sessionType = null;
        private static object? eligibleWidths;
        private static object? cliConfig;

        private static string PayloadParser(object? payload = null, bool alreadyJson = false)
        {
            if (alreadyJson)
            {
                return payload is null ? "" : payload.ToString();
            }
            return JsonSerializer.Serialize(payload).ToString();
        }

        internal static void setHttpClient(HttpClient client)
        {
            _http = client;
        }

        internal static HttpClient getHttpClient() {
            if (_http == null) {
                lock (_httpLock) {
                    if (_http == null) {
                        var client = new HttpClient();
                        client.Timeout = TimeSpan.FromMinutes(10);
                        _http = client;
                    }
                }
            }

            return _http;
        }

        internal static void setSessionType(String? type)
        {
            lock (_stateLock) { sessionType = type; }
        }

        internal static void setEligibleWidths(object widths)
        {
            eligibleWidths = widths;
        }

        internal static void setCliConfig(object config)
        {
            cliConfig = config;
        }

        // Added isJson since current JSON parsing doesn’t support nested objects and thats why we using different lib
        private static dynamic Request(string endpoint, object? payload = null, bool isJson = false)
        {
            StringContent? body = payload == null ? null : new StringContent(
                PayloadParser(payload, isJson), Encoding.UTF8, "application/json");
            
            HttpClient httpClient = getHttpClient();
            Task<HttpResponseMessage> apiTask = body != null
                ? httpClient.PostAsync($"{CLI_API}{endpoint}", body)
                : httpClient.GetAsync($"{CLI_API}{endpoint}");
            apiTask.Wait();

            HttpResponseMessage response = apiTask.Result;
            response.EnsureSuccessStatusCode();

            Task<string> contentTask = response.Content.ReadAsStringAsync();
            contentTask.Wait();

            IEnumerable<string>? version = null;
            response.Headers.TryGetValues("x-percy-core-version", out version);

            return new {
                version = version == null ? null : version.First(),
                content = contentTask.Result
            };
        }

        // Guards _enabled/sessionType/eligibleWidths/cliConfig/_cacheGen; never held
        // across HTTP. Fetches publish only if no ResetInternalCaches() ran meanwhile.
        private static readonly object _stateLock = new object();
        // Single-flights the first healthcheck. Lock order: _healthcheckLock -> _stateLock.
        private static readonly object _healthcheckLock = new object();
        private static int _cacheGen = 0;

        private static volatile string? _dom = null;
        private static string GetPercyDOM()
        {
            var dom = _dom;
            if (dom != null) return dom;
            int gen;
            lock (_stateLock) { gen = _cacheGen; }
            dom = Request("/percy/dom.js").content;
            lock (_stateLock) { if (gen == _cacheGen) _dom = dom; }
            return dom;
        }

        internal static string? CurrentSessionType()
        {
            lock (_stateLock) { return sessionType; }
        }

        private static bool? _enabled = null;
        public static Func<bool> Enabled = () =>
        {
            lock (_healthcheckLock)
            {
                int gen;
                lock (_stateLock)
                {
                    if (_enabled != null) return (bool) _enabled;
                    gen = _cacheGen;
                }
                return CheckEnabled(gen);
            }
        };

        private static bool CheckEnabled(int gen)
        {
            try
            {
                dynamic res = Request("/percy/healthcheck");
                dynamic data = JsonSerializer.Deserialize<dynamic>(res.content);

                if (data.GetProperty("success").GetBoolean() != true)
                {
                    throw new Exception(data.error);
                }
                else if (res.version == null)
                {
                    Log("You may be using @percy/agent " +
                        "which is no longer supported by this SDK. " +
                        "Please uninstall @percy/agent and install @percy/cli instead. " +
                        "https://www.browserstack.com/docs/percy/migration/migrate-to-cli");
                    return CommitHealthcheck(gen, false);
                }
                string major = ((string) res.version).Split('.')[0];
                if (major != "1" && major != "2")
                {
                    Log($"Unsupported Percy CLI version, {res.version}. " +
                        "This SDK supports Percy CLI 1.x and 2.x. " +
                        "Update the Percy SDK or CLI. Snapshots are disabled.");
                    return CommitHealthcheck(gen, false);
                }
                else
                {
                    data.TryGetProperty("type", out JsonElement type);
                    data.TryGetProperty("widths", out JsonElement widths);
                    data.TryGetProperty("config", out JsonElement config);
                    return CommitHealthcheck(gen, true, type.ToString(), widths, config);
                }
            }
            catch (Exception error)
            {
                Log("Percy is not running, disabling snapshots");
                Log<Exception>(error, "debug");
                return CommitHealthcheck(gen, false);
            }
        }

        // Publishes the healthcheck result unless a reset happened while it was in flight.
        private static bool CommitHealthcheck(int gen, bool enabled,
            string? type = null, object? widths = null, object? config = null)
        {
            lock (_stateLock)
            {
                if (gen != _cacheGen) return enabled;
                if (enabled)
                {
                    eligibleWidths = widths;
                    sessionType = type;
                    cliConfig = config;
                }
                _enabled = enabled;
                return enabled;
            }
        }
        public class Region 
        { 
            public RegionElementSelector elementSelector { get; set; } 
            public RegionPadding padding { get; set; } 
            public string algorithm { get; set; } 
            public RegionConfiguration configuration { get; set; } 
            public RegionAssertion assertion { get; set; } 

            // Rename the nested class to RegionElementSelector or another unique name
            public class RegionElementSelector 
            { 
                public RegionBoundingBox boundingBox { get; set; } 
                public string elementXpath { get; set; } 
                public string elementCSS { get; set; } 
            } 

            public class RegionBoundingBox 
            { 
                public int top { get; set; } 
                public int left { get; set; } 
                public int width { get; set; } 
                public int height { get; set; } 
            } 

            public class RegionPadding 
            { 
                public int top { get; set; } 
                public int left { get; set; } 
                public int right { get; set; } 
                public int bottom { get; set; } 
            } 

            public class RegionConfiguration 
            { 
                public int? diffSensitivity { get; set; } 
                public double? imageIgnoreThreshold { get; set; } 
                public bool? carouselsEnabled { get; set; } 
                public bool? bannersEnabled { get; set; } 
                public bool? adsEnabled { get; set; } 
            } 

            public class RegionAssertion 
            { 
                public double? diffIgnoreThreshold { get; set; } 
            }
        }


        public static Region CreateRegion(
            Region.RegionBoundingBox? boundingBox = null,
            string? elementXpath = null,
            string? elementCSS = null,
            Region.RegionPadding? padding = null,
            string algorithm = "ignore",
            int? diffSensitivity = null,
            double? imageIgnoreThreshold = null,
            bool? carouselsEnabled = null,
            bool? bannersEnabled = null,
            bool? adsEnabled = null,
            double? diffIgnoreThreshold = null)
        {
            var elementSelector = new Region.RegionElementSelector
            {
                boundingBox = boundingBox,
                elementXpath = elementXpath,
                elementCSS = elementCSS
            };

            var region = new Region
            {
                algorithm = algorithm,
                elementSelector = elementSelector,
                padding = padding
            };

            if (new[] { "standard", "intelliignore" }.Contains(algorithm))
            {
                var configuration = new Region.RegionConfiguration
                {
                    diffSensitivity = diffSensitivity,
                    imageIgnoreThreshold = imageIgnoreThreshold,
                    carouselsEnabled = carouselsEnabled,
                    bannersEnabled = bannersEnabled,
                    adsEnabled = adsEnabled
                };

                // Check if any configuration value is set and add it to the region
                if (configuration.diffSensitivity.HasValue || 
                    configuration.imageIgnoreThreshold.HasValue || 
                    configuration.carouselsEnabled.HasValue || 
                    configuration.bannersEnabled.HasValue || 
                    configuration.adsEnabled.HasValue)
                {
                    region.configuration = configuration;
                }
            }

            if (diffIgnoreThreshold.HasValue)
            {
                region.assertion = new Region.RegionAssertion
                {
                    diffIgnoreThreshold = diffIgnoreThreshold
                };
            }

            return region;
        }
        // Default cap on nested CORS iframe recursion. Inlined from @percy/sdk-utils
        // (DEFAULT_MAX_FRAME_DEPTH) because .NET has no equivalent package.
        internal const int DEFAULT_MAX_FRAME_DEPTH = 5;
        internal const int MAX_ALLOWED_FRAME_DEPTH = 10;

        // In-browser script that enumerates iframes and reports each frame's src,
        // srcdoc, percyElementId, data-percy-ignore presence, and whether it matches
        // any ignore selector. Returned as a JSON array (List<object> of Dictionaries
        // when read back through Selenium's executor).
        internal const string ENUMERATE_IFRAMES_SCRIPT =
            "var selectors = arguments[0] || [];" +
            "var iframes = document.querySelectorAll('iframe');" +
            "var result = [];" +
            "for (var i = 0; i < iframes.length; i++) {" +
            "  var frame = iframes[i];" +
            "  var matchesIgnore = false;" +
            "  for (var j = 0; j < selectors.length; j++) {" +
            "    try { if (frame.matches(selectors[j])) { matchesIgnore = true; break; } } catch (e) {}" +
            "  }" +
            "  result.push({" +
            "    src: frame.src || ''," +
            "    srcdoc: frame.getAttribute('srcdoc')," +
            "    percyElementId: frame.getAttribute('data-percy-element-id')," +
            "    dataPercyIgnore: frame.hasAttribute('data-percy-ignore')," +
            "    matchesIgnoreSelector: matchesIgnore," +
            "    index: i" +
            "  });" +
            "}" +
            "return result;";

        internal static bool IsUnsupportedIframeSrc(string? src)
        {
            if (string.IsNullOrEmpty(src)) return true;
            // Canonical list mirrors @percy/sdk-utils BROWSER_INTERNAL_PREFIXES and
            // the protractor port (#708). `file:` is included to block local-FS
            // iframes that could leak filesystem content into snapshots.
            string[] prefixes = {
                "about:", "chrome:", "chrome-extension:", "devtools:",
                "edge:", "opera:", "view-source:", "data:", "javascript:",
                "blob:", "vbscript:", "file:"
            };
            foreach (var p in prefixes)
            {
                if (src.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        internal static string GetOrigin(string? url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            try
            {
                Uri uri = new Uri(url);
                return $"{uri.Scheme}://{uri.Authority}";
            }
            catch
            {
                return "";
            }
        }

        // Clamp user-supplied iframe nesting depth to a safe range. Mirrors
        // @percy/sdk-utils clampFrameDepth and the JS SDKs:
        //   * depth <= 0   -> "use default" (DEFAULT_MAX_FRAME_DEPTH = 5).
        //                    `0` is deliberately treated as "unset / use default"
        //                    rather than "disable iframe capture" — matching
        //                    sdk-utils so users who explicitly pass `0` (e.g.
        //                    from a config file with an unset value) get the
        //                    standard depth instead of silently disabling
        //                    capture. To disable nested capture, omit the
        //                    option or use `data-percy-ignore` /
        //                    `ignoreIframeSelectors`.
        //   * depth >  MAX_ALLOWED_FRAME_DEPTH -> capped at the hard ceiling.
        //   * otherwise    -> returned as-is.
        // If this semantic ever needs to change to "0 disables", do it across
        // all Percy SDKs at once via sdk-utils first.
        internal static int ClampFrameDepth(int depth, int defaultMax = DEFAULT_MAX_FRAME_DEPTH)
        {
            // Intentionally maps 0 -> default (see comment above). Negative
            // values also collapse here as a defensive fallback.
            if (depth <= 0) return defaultMax;
            if (depth > MAX_ALLOWED_FRAME_DEPTH) return MAX_ALLOWED_FRAME_DEPTH;
            return depth;
        }

        // Accept either a single string or a list of strings as the
        // ignoreIframeSelectors input, normalize to a flat List<string>, and
        // strip any non-string / empty entries.
        internal static List<string> NormalizeIgnoreSelectors(object? input)
        {
            var result = new List<string>();
            if (input == null) return result;
            if (input is string s)
            {
                if (!string.IsNullOrWhiteSpace(s)) result.Add(s);
                return result;
            }
            if (input is System.Collections.IEnumerable enumerable)
            {
                foreach (var item in enumerable)
                {
                    if (item is string str && !string.IsNullOrWhiteSpace(str))
                        result.Add(str);
                }
            }
            return result;
        }

        private static int ResolveMaxFrameDepth(Dictionary<string, object>? options)
        {
            int? candidate = null;
            if (options != null && options.TryGetValue("maxIframeDepth", out object? v) && v != null)
            {
                if (v is int iv) candidate = iv;
                else if (v is long lv) candidate = (int)lv;
                else if (int.TryParse(v.ToString(), out int parsed)) candidate = parsed;
            }
            if (candidate == null && cliConfig != null)
            {
                try
                {
                    JsonElement config = (JsonElement)cliConfig;
                    if (config.TryGetProperty("snapshot", out JsonElement snap) &&
                        snap.TryGetProperty("maxIframeDepth", out JsonElement md) &&
                        md.ValueKind == JsonValueKind.Number)
                    {
                        candidate = md.GetInt32();
                    }
                }
                catch { /* fall through */ }
            }
            return ClampFrameDepth(candidate ?? DEFAULT_MAX_FRAME_DEPTH);
        }

        private static List<string> ResolveIgnoreSelectors(Dictionary<string, object>? options)
        {
            object? raw = null;
            if (options != null && options.TryGetValue("ignoreIframeSelectors", out object? optVal))
            {
                raw = optVal;
            }
            else if (cliConfig != null)
            {
                try
                {
                    JsonElement config = (JsonElement)cliConfig;
                    if (config.TryGetProperty("snapshot", out JsonElement snap) &&
                        snap.TryGetProperty("ignoreIframeSelectors", out JsonElement sel))
                    {
                        if (sel.ValueKind == JsonValueKind.String)
                        {
                            raw = sel.GetString();
                        }
                        else if (sel.ValueKind == JsonValueKind.Array)
                        {
                            var list = new List<string>();
                            foreach (var item in sel.EnumerateArray())
                                if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString() ?? "");
                            raw = list;
                        }
                    }
                }
                catch { /* fall through */ }
            }
            return NormalizeIgnoreSelectors(raw);
        }

        // Raised inside ProcessFrameTree when SwitchTo().ParentFrame() (or its
        // fallback) cannot reliably return us to the parent context. Carries
        // whatever frames the recursion managed to capture before the failure
        // so callers can still ship a partial result.
        public class PercyContextLostException : Exception
        {
            public List<Dictionary<string, object>> PartialCapture { get; set; }
            public PercyContextLostException(string message, Exception? inner = null)
                : base(message, inner)
            {
                PartialCapture = new List<Dictionary<string, object>>();
            }
        }

        // Metadata for an iframe discovered via ENUMERATE_IFRAMES_SCRIPT. Built from
        // the raw Dictionary returned by the in-browser script so the rest of the
        // C# code can deal with typed fields instead of dynamic property access.
        internal class IframeInfo
        {
            public string Src = "";
            public string? Srcdoc;
            public string? PercyElementId;
            public bool DataPercyIgnore;
            public bool MatchesIgnoreSelector;
            public int Index;

            public static IframeInfo FromDictionary(IDictionary<string, object?> d)
            {
                var info = new IframeInfo();
                if (d.TryGetValue("src", out object? src) && src != null) info.Src = src.ToString() ?? "";
                if (d.TryGetValue("srcdoc", out object? sd)) info.Srcdoc = sd?.ToString();
                if (d.TryGetValue("percyElementId", out object? pid)) info.PercyElementId = pid?.ToString();
                if (d.TryGetValue("dataPercyIgnore", out object? dpi)) info.DataPercyIgnore = Convert.ToBoolean(dpi);
                if (d.TryGetValue("matchesIgnoreSelector", out object? mis)) info.MatchesIgnoreSelector = Convert.ToBoolean(mis);
                if (d.TryGetValue("index", out object? idx) && idx != null && int.TryParse(idx.ToString(), out int parsed))
                    info.Index = parsed;
                return info;
            }
        }

        // Enumerate iframes in the current frame context. Returns a list of
        // IframeInfo. Each entry carries enough metadata for ShouldSkipIframe to
        // decide whether to recurse without re-querying the DOM.
        private static List<IframeInfo> EnumerateIframes(WebDriver driver, List<string> ignoreSelectors)
        {
            var raw = driver.ExecuteScript(ENUMERATE_IFRAMES_SCRIPT, ignoreSelectors);
            var result = new List<IframeInfo>();
            var items = raw as System.Collections.IEnumerable;
            if (items == null) return result;
            foreach (var item in items)
            {
                // Selenium decodes each JS object-literal entry into a
                // Dictionary<string, object>. At runtime the nullable reference
                // annotation on the value type is erased, so a
                // Dictionary<string, object> always satisfies
                // `is IDictionary<string, object?>` — this single arm therefore
                // handles every dictionary shape Selenium can return. (A prior
                // `else if (item is Dictionary<string, object>)` fallback was
                // dead code for exactly this reason and was removed.)
                if (item is IDictionary<string, object?> dict)
                {
                    result.Add(IframeInfo.FromDictionary(dict));
                }
            }
            return result;
        }

        // Decide whether to skip a discovered iframe, comparing its origin to
        // the IMMEDIATE parent's origin (passed in by the caller) rather than
        // the top-level page origin — this is how nested CORS iframes get
        // detected when the parent itself is cross-origin.
        internal static bool ShouldSkipIframe(IframeInfo iframe, string parentOrigin)
        {
            if (iframe.DataPercyIgnore)
            {
                Log($"Skipping iframe marked with data-percy-ignore: {iframe.Src}", "debug");
                return true;
            }
            if (iframe.MatchesIgnoreSelector)
            {
                Log($"Skipping iframe matching ignoreIframeSelectors: {iframe.Src}", "debug");
                return true;
            }
            if (string.IsNullOrEmpty(iframe.Src) || IsUnsupportedIframeSrc(iframe.Src))
            {
                if (!string.IsNullOrEmpty(iframe.Src))
                    Log($"Skipping unsupported iframe src: {iframe.Src}", "debug");
                return true;
            }
            if (!string.IsNullOrEmpty(iframe.Srcdoc))
            {
                Log($"Skipping srcdoc iframe at index {iframe.Index}", "debug");
                return true;
            }
            string frameOrigin = GetOrigin(iframe.Src);
            if (string.IsNullOrEmpty(frameOrigin))
            {
                Log($"Skipping iframe with invalid URL: {iframe.Src}", "debug");
                return true;
            }
            if (frameOrigin == parentOrigin)
            {
                Log($"Skipping same-origin iframe: {iframe.Src}", "debug");
                return true;
            }
            if (string.IsNullOrEmpty(iframe.PercyElementId))
            {
                Log($"Skipping cross-origin iframe without data-percy-element-id: {iframe.Src}", "debug");
                return true;
            }
            return false;
        }

        // Context threaded through recursive ProcessFrameTree calls so we don't
        // re-resolve options/depth on every level.
        internal class FrameTreeContext
        {
            public int MaxFrameDepth;
            public List<string> IgnoreSelectors = new List<string>();
            public Dictionary<string, object> SerializeOptions = new Dictionary<string, object>();
            public string DomJs = "";
        }

        // Switch into the iframe described by `info`, serialize its DOM, then
        // recurse into any nested cross-origin iframes. Restores the parent
        // context on exit via SwitchTo().ParentFrame(). Bounded by
        // ctx.MaxFrameDepth. `ancestorUrls` carries the chain of frame URLs
        // above us so cyclic A->B->A graphs terminate after one capture per
        // unique URL instead of running to MAX depth.
        private static List<Dictionary<string, object>> ProcessFrameTree(
            WebDriver driver,
            IframeInfo info,
            int depth,
            HashSet<string> ancestorUrls,
            FrameTreeContext ctx)
        {
            var collected = new List<Dictionary<string, object>>();
            if (depth > ctx.MaxFrameDepth)
            {
                Log($"Reached max iframe nesting depth ({ctx.MaxFrameDepth}); stopping at {info.Src}", "debug");
                return collected;
            }
            if (ancestorUrls.Contains(info.Src))
            {
                Log($"Skipping cyclic iframe ({info.Src} appears in ancestor chain)", "debug");
                return collected;
            }

            bool switchedIn = false;
            Exception? capturedError = null;
            try
            {
                Log($"Processing cross-origin iframe (depth {depth}): {info.Src}", "debug");

                // Look up the iframe element by data-percy-element-id rather than
                // index so we tolerate DOM reorders between enumeration and switch.
                IWebElement? element = null;
                try
                {
                    element = (IWebElement)driver.ExecuteScript(
                        "return document.querySelector('iframe[data-percy-element-id=\"' + arguments[0] + '\"]');",
                        info.PercyElementId);
                }
                catch (Exception e)
                {
                    Log($"Could not resolve iframe element for percyElementId {info.PercyElementId}: {e.Message}", "warn");
                }
                if (element == null)
                {
                    Log($"Could not find iframe element with data-percy-element-id: {info.PercyElementId}", "warn");
                    return collected;
                }

                driver.SwitchTo().Frame(element);
                switchedIn = true;

                // Post-switch URL re-check: the frame may have navigated to an
                // unsupported URL (about:blank, javascript:, data:, ...) after the
                // src attribute was first read. Skip those before serializing.
                string? frameUrl = null;
                try
                {
                    frameUrl = driver.ExecuteScript("return document.URL")?.ToString();
                }
                catch (Exception e)
                {
                    Log($"Could not read document.URL inside frame {info.Src}: {e.Message}", "debug");
                }
                if (!string.IsNullOrEmpty(frameUrl) && IsUnsupportedIframeSrc(frameUrl))
                {
                    Log($"Skipping iframe whose document loaded an unsupported URL: {frameUrl}", "debug");
                    return collected;
                }
                if (string.IsNullOrEmpty(frameUrl)) frameUrl = info.Src;

                // Inject PercyDOM into the cross-origin frame and serialize.
                // enableJavaScript=true is mandatory: it disables the in-DOM
                // iframe serializer (we recurse manually instead).
                driver.ExecuteScript(ctx.DomJs);
                var serializeOptions = new Dictionary<string, object>(ctx.SerializeOptions)
                {
                    ["enableJavaScript"] = true
                };
                string optsJson = JsonSerializer.Serialize(serializeOptions);
                Dictionary<string, object>? snapshot = null;
                try
                {
                    snapshot = (Dictionary<string, object>)driver.ExecuteScript(
                        $"return PercyDOM.serialize({optsJson})");
                }
                catch (Exception e)
                {
                    Log($"Serialization failed for frame {info.Src}: {e.Message}", "warn");
                    return collected;
                }

                if (snapshot == null)
                {
                    Log($"Serialization returned empty result for frame: {info.Src}", "warn");
                    return collected;
                }

                Log($"Captured cross-origin iframe (depth {depth}): {frameUrl}", "debug");

                collected.Add(new Dictionary<string, object>
                {
                    ["frameUrl"] = frameUrl,
                    ["iframeData"] = new Dictionary<string, object> { ["percyElementId"] = info.PercyElementId! },
                    ["iframeSnapshot"] = snapshot
                });

                // Recurse into nested cross-origin iframes if we haven't hit the cap.
                if (depth < ctx.MaxFrameDepth)
                {
                    string currentOrigin = GetOrigin(frameUrl);
                    var children = EnumerateIframes(driver, ctx.IgnoreSelectors);
                    var nextAncestors = new HashSet<string>(ancestorUrls);
                    nextAncestors.Add(frameUrl);
                    nextAncestors.Add(info.Src);
                    foreach (var child in children)
                    {
                        if (ShouldSkipIframe(child, currentOrigin)) continue;
                        var nested = ProcessFrameTree(driver, child, depth + 1, nextAncestors, ctx);
                        if (nested.Count > 0) collected.AddRange(nested);
                    }
                }

                return collected;
            }
            catch (PercyContextLostException ctxLost)
            {
                // Merge any partial capture into the inner exception's payload
                // before propagating, so the top-level caller gets every frame
                // serialized before the context was lost.
                if (ctxLost.PartialCapture != null && ctxLost.PartialCapture.Count > 0)
                {
                    collected.AddRange(ctxLost.PartialCapture);
                }
                ctxLost.PartialCapture = collected;
                throw;
            }
            catch (Exception e)
            {
                Log($"Failed to process cross-origin iframe {info.Src}: {e.Message}", "warn");
                capturedError = e;
                return collected;
            }
            finally
            {
                if (switchedIn)
                {
                    try
                    {
                        driver.SwitchTo().ParentFrame();
                    }
                    catch (Exception e)
                    {
                        Log($"Failed to switch back to parent frame: {e.Message}", "warn");
                        try { driver.SwitchTo().DefaultContent(); } catch { /* ignore */ }
                        if (depth > 1)
                        {
                            var err = new PercyContextLostException(
                                $"Lost parent frame context: {e.Message}", capturedError);
                            err.PartialCapture = collected;
                            throw err;
                        }
                    }
                }
            }
        }

        // Walk top-level iframes, recurse via ProcessFrameTree, and roll up the
        // results. Mirrors @percy/sdk-utils captureCorsIframes.
        private static List<Dictionary<string, object>> CaptureCorsIframes(
            WebDriver driver,
            string pageUrl,
            FrameTreeContext ctx)
        {
            var corsIframes = new List<Dictionary<string, object>>();
            try
            {
                var topLevel = EnumerateIframes(driver, ctx.IgnoreSelectors);
                if (topLevel.Count == 0) return corsIframes;

                Log($"Found {topLevel.Count} top-level iframe(s)", "debug");
                string pageOrigin = GetOrigin(pageUrl);

                foreach (var iframe in topLevel)
                {
                    if (ShouldSkipIframe(iframe, pageOrigin)) continue;
                    try
                    {
                        var entries = ProcessFrameTree(driver, iframe, 1,
                            new HashSet<string> { pageUrl }, ctx);
                        if (entries.Count > 0) corsIframes.AddRange(entries);
                    }
                    catch (PercyContextLostException ctxLost)
                    {
                        Log("Aborting further nested CORS capture due to lost frame context", "warn");
                        if (ctxLost.PartialCapture != null && ctxLost.PartialCapture.Count > 0)
                            corsIframes.AddRange(ctxLost.PartialCapture);
                        break;
                    }
                }

                Log($"Captured {corsIframes.Count} cross-origin iframe(s)", "debug");
            }
            catch (Exception e)
            {
                Log($"Error capturing CORS iframes: {e.Message}", "warn");
            }
            return corsIframes;
        }

        // Use Chrome DevTools Protocol to discover closed shadow roots (which are
        // invisible to JS — `el.shadowRoot` is null) and expose each one to the
        // page via a window-bound WeakMap. PercyDOM.serialize() looks up the map
        // when cloning shadow hosts so the closed content is included in the
        // snapshot. No-op on non-Chrome drivers / when CDP isn't reachable.
        // Re-prime after page reloads — the WeakMap lives on `window` and is
        // wiped along with the rest of the document.
        internal static void ExposeClosedShadowRoots(WebDriver driver)
        {
            if (!IsChromeBrowser(driver)) return;
            MethodInfo? executeCdp = driver.GetType().GetMethod(
                "ExecuteCdpCommand", new[] { typeof(string), typeof(Dictionary<string, object>) });
            if (executeCdp == null)
            {
                Log("ExecuteCdpCommand unavailable on driver; skipping closed shadow root exposure", "debug");
                return;
            }

            // Adapt the reflected MethodInfo to a Func so the core flow can be
            // unit-tested with a fake invoker. ScriptRunner is a small adapter
            // around driver.ExecuteScript for the same reason.
            Func<string, Dictionary<string, object>, object?> cdpInvoker = (cmd, args) =>
                executeCdp.Invoke(driver, new object[] { cmd, args ?? new Dictionary<string, object>() });
            Action<string> scriptRunner = (script) => driver.ExecuteScript(script);
            Func<string> pageUrlGetter = () => {
                try { return driver.Url ?? ""; }
                catch (Exception e) {
                    Log($"Could not read driver.Url for shadow walk origin: {e.Message}", "debug");
                    return "";
                }
            };

            RunClosedShadowRootExposure(cdpInvoker, scriptRunner, pageUrlGetter);
        }

        // Pure-logic core of ExposeClosedShadowRoots, factored out so unit
        // tests can drive it with a fake CDP invoker and assert that
        // DOM.disable always runs in the finally branch when DOM.enable
        // succeeded — and stays unsent when DOM.enable itself threw.
        internal static void RunClosedShadowRootExposure(
            Func<string, Dictionary<string, object>, object?> cdpInvoker,
            Action<string> scriptRunner,
            Func<string> pageUrlGetter)
        {
            bool domEnabled = false;
            try
            {
                cdpInvoker("DOM.enable", new Dictionary<string, object>());
                domEnabled = true;

                var getDocResult = cdpInvoker("DOM.getDocument",
                    new Dictionary<string, object> { ["depth"] = -1, ["pierce"] = true });
                if (getDocResult == null) return;

                // The .NET ExecuteCdpCommand returns a Dictionary<string, object>
                // whose values are JSON-decoded. Pull out the root node and walk it.
                var docDict = getDocResult as IDictionary<string, object>;
                if (docDict == null || !docDict.TryGetValue("root", out object? rootObj) || rootObj == null)
                    return;

                // Compute the top-level page origin once so the walker can
                // recurse INTO same-origin child frame documents (those share
                // the parent's JS realm, so writing into window.__percyClosedShadowRoots
                // works) but still skip cross-origin frames (different realm).
                string pageOrigin = GetOrigin(pageUrlGetter() ?? "");

                var closedPairs = new List<(long host, long shadow)>();
                CollectClosedShadowRoots(rootObj, closedPairs, pageOrigin);

                if (closedPairs.Count == 0) return;
                Log($"Found {closedPairs.Count} closed shadow root(s), exposing via CDP", "debug");

                // Prime the WeakMap on the page first (same key as PercyDOM uses).
                scriptRunner(
                    "window.__percyClosedShadowRoots = window.__percyClosedShadowRoots || new WeakMap();");

                foreach (var pair in closedPairs)
                {
                    try
                    {
                        var hostResolve = cdpInvoker("DOM.resolveNode",
                            new Dictionary<string, object> { ["backendNodeId"] = pair.host })
                            as IDictionary<string, object>;
                        var shadowResolve = cdpInvoker("DOM.resolveNode",
                            new Dictionary<string, object> { ["backendNodeId"] = pair.shadow })
                            as IDictionary<string, object>;
                        string? hostObjectId = ExtractObjectId(hostResolve);
                        string? shadowObjectId = ExtractObjectId(shadowResolve);
                        if (hostObjectId == null || shadowObjectId == null) continue;

                        var args = new List<object> {
                            new Dictionary<string, object> { ["objectId"] = shadowObjectId }
                        };
                        cdpInvoker("Runtime.callFunctionOn", new Dictionary<string, object> {
                            ["functionDeclaration"] = "function(shadowRoot) { window.__percyClosedShadowRoots.set(this, shadowRoot); }",
                            ["objectId"] = hostObjectId,
                            ["arguments"] = args
                        });
                    }
                    catch (Exception e)
                    {
                        Log($"Failed to expose one closed shadow root: {e.Message}", "debug");
                    }
                }
            }
            catch (Exception e)
            {
                Log($"Could not expose closed shadow roots via CDP: {e.Message}", "debug");
            }
            finally
            {
                // Release the DOM domain so subsequent CDP commands don't keep
                // emitting DOM events for this session. Best-effort — we don't
                // care if disable fails (session already closed, etc.).
                // Only sent when DOM.enable previously succeeded; if DOM.enable
                // itself threw, domEnabled stays false and we don't send a
                // spurious DOM.disable.
                if (domEnabled)
                {
                    try { cdpInvoker("DOM.disable", new Dictionary<string, object>()); }
                    catch (Exception) { /* defensive */ }
                }
            }
        }

        // Walk a CDP DOM node tree collecting (hostBackendNodeId,
        // shadowBackendNodeId) pairs for every closed shadow root.
        //
        // When the walker encounters an iframe node (CDP exposes the nested
        // document as `contentDocument`), it decides whether to recurse based
        // on the document's `documentURL`:
        //   * Same origin as the top-level page  -> recurse INTO contentDocument.
        //     The frame shares the parent's JS realm, so closed shadow roots
        //     discovered inside it can be written into the same
        //     window.__percyClosedShadowRoots WeakMap that PercyDOM.serialize
        //     reads. Without this, same-origin iframes silently skipped the
        //     entire closed-shadow walk.
        //   * Cross origin  -> skip. Different JS realm; the host objectIds
        //     resolved by DOM.resolveNode wouldn't belong to our page's
        //     execution context anyway.
        //   * pageOrigin empty / contentDocument missing documentURL -> skip,
        //     defensive default (matches prior behavior).
        internal static void CollectClosedShadowRoots(
            object nodeObj, List<(long, long)> pairs, string pageOrigin)
        {
            var node = nodeObj as IDictionary<string, object>;
            if (node == null) return;

            // Child frame document handling. CDP attaches `contentDocument` to
            // iframe / frame nodes. Decide whether to recurse into the nested
            // document based on origin compared to the top-level page.
            if (node.TryGetValue("contentDocument", out object? contentDocRaw) && contentDocRaw != null)
            {
                var contentDoc = contentDocRaw as IDictionary<string, object>;
                if (contentDoc == null) return;
                string? docUrl = contentDoc.TryGetValue("documentURL", out object? du) ? du?.ToString() : null;
                if (string.IsNullOrEmpty(pageOrigin) || string.IsNullOrEmpty(docUrl))
                {
                    // Defensive: we can't prove same-origin, so skip — matches
                    // pre-fix behavior for the unknown case.
                    return;
                }
                string frameOrigin = GetOrigin(docUrl);
                if (frameOrigin != pageOrigin)
                {
                    Log($"Skipping cross-origin frame document during closed-shadow walk: {docUrl}", "debug");
                    return;
                }
                // Same-origin frame: walk into the contentDocument as if it
                // were any other subtree. Closed shadow roots found inside
                // share the parent window's __percyClosedShadowRoots map.
                CollectClosedShadowRoots(contentDoc, pairs, pageOrigin);
                // Continue with this node's own children/shadowRoots below
                // (e.g. the iframe element itself could host a shadow root).
            }

            if (node.TryGetValue("shadowRoots", out object? srRaw) && srRaw is System.Collections.IEnumerable shadowRoots)
            {
                long? hostId = TryGetLong(node, "backendNodeId");
                foreach (var srItem in shadowRoots)
                {
                    var sr = srItem as IDictionary<string, object>;
                    if (sr == null) continue;
                    string? type = sr.TryGetValue("shadowRootType", out object? t) ? t?.ToString() : null;
                    long? shadowId = TryGetLong(sr, "backendNodeId");
                    if (type == "closed" && hostId.HasValue && shadowId.HasValue)
                    {
                        pairs.Add((hostId.Value, shadowId.Value));
                    }
                    CollectClosedShadowRoots(sr, pairs, pageOrigin);
                }
            }

            if (node.TryGetValue("children", out object? childrenRaw) && childrenRaw is System.Collections.IEnumerable children)
            {
                foreach (var child in children) CollectClosedShadowRoots(child, pairs, pageOrigin);
            }
        }

        private static long? TryGetLong(IDictionary<string, object> dict, string key)
        {
            if (!dict.TryGetValue(key, out object? raw) || raw == null) return null;
            if (raw is long l) return l;
            if (raw is int i) return i;
            if (long.TryParse(raw.ToString(), out long parsed)) return parsed;
            return null;
        }

        private static string? ExtractObjectId(IDictionary<string, object>? resolveResult)
        {
            if (resolveResult == null) return null;
            if (!resolveResult.TryGetValue("object", out object? obj)) return null;
            var objDict = obj as IDictionary<string, object>;
            if (objDict == null) return null;
            return objDict.TryGetValue("objectId", out object? id) ? id?.ToString() : null;
        }

        // Readiness gate: runs PercyDOM.waitForReady via
        // ExecuteAsyncScript (callback signal) BEFORE serialize. Graceful on
        // old CLIs that lack waitForReady. Returns diagnostics for attachment.
        //
        // Config precedence: per-snapshot options["readiness"] is shallow-
        // merged over cliConfig.snapshot.readiness so a partial per-snapshot
        // override inherits global keys (notably preset: disabled).
        internal static object? WaitForReady(WebDriver driver, Dictionary<string, object>? options)
        {
            var readiness = ResolveReadinessConfig(options);
            string readinessJson = JsonSerializer.Serialize(readiness);

            if (readiness.TryGetValue("preset", out var preset) && (preset as string) == "disabled")
            {
                return null;
            }

            // Match the driver's async-script timeout to readiness.timeoutMs so
            // a higher user-configured timeout isn't silently capped by WebDriver.
            TimeSpan? previousTimeout = null;
            if (readiness.TryGetValue("timeoutMs", out var timeoutObj) &&
                TryToLong(timeoutObj, out long timeoutMs) && timeoutMs > 0)
            {
                try
                {
                    previousTimeout = driver.Manage().Timeouts().AsynchronousJavaScript;
                    driver.Manage().Timeouts().AsynchronousJavaScript =
                        TimeSpan.FromMilliseconds(timeoutMs + 2000);
                }
                catch { previousTimeout = null; /* best-effort */ }
            }

            string script =
                "var cfg = " + readinessJson + ";"
                + "var done = arguments[arguments.length - 1];"
                + "try {"
                + "  if (typeof PercyDOM !== 'undefined' && typeof PercyDOM.waitForReady === 'function') {"
                + "    PercyDOM.waitForReady(cfg).then(function(r){ done(r); }).catch(function(){ done(); });"
                + "  } else { done(); }"
                + "} catch (e) { done(); }";
            try
            {
                return driver.ExecuteAsyncScript(script);
            }
            catch (Exception e)
            {
                Log($"waitForReady failed, proceeding to serialize: {e.Message}", "debug");
                return null;
            }
            finally
            {
                if (previousTimeout.HasValue)
                {
                    try { driver.Manage().Timeouts().AsynchronousJavaScript = previousTimeout.Value; }
                    catch { /* best-effort */ }
                }
            }
        }

        private static bool TryToLong(object? value, out long result)
        {
            result = 0;
            if (value == null) return false;
            try { result = Convert.ToInt64(value); return true; }
            catch { return false; }
        }

        // Shallow-merge of global (cliConfig.snapshot.readiness) and per-snapshot
        // (options["readiness"]) readiness config. Per-snapshot keys win.
        private static Dictionary<string, object?> ResolveReadinessConfig(Dictionary<string, object>? options)
        {
            var merged = new Dictionary<string, object?>();
            if (cliConfig is JsonElement cfg &&
                cfg.ValueKind == JsonValueKind.Object &&
                cfg.TryGetProperty("snapshot", out JsonElement snap) &&
                snap.ValueKind == JsonValueKind.Object &&
                snap.TryGetProperty("readiness", out JsonElement rd) &&
                rd.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in rd.EnumerateObject())
                {
                    merged[prop.Name] = JsonElementToObject(prop.Value);
                }
            }
            if (options != null && options.TryGetValue("readiness", out var perSnapshot) && perSnapshot is Dictionary<string, object> perDict)
            {
                foreach (var kv in perDict) merged[kv.Key] = kv.Value;
            }
            return merged;
        }

        private static object? JsonElementToObject(JsonElement el)
        {
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.TryGetInt64(out var l) ? (object)l : el.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => el.GetRawText()
            };
        }

        private static dynamic getSerializedDom(
            WebDriver driver,
            object cookies,
            Dictionary<string, object>? options,
            string? domJs = null)
        {
            // Readiness gate before serialize. Graceful on old CLI.
            object? readinessDiagnostics = WaitForReady(driver, options);

            // Strip `readiness` from forwarded serialize args — it's consumed by
            // WaitForReady upstream, not a PercyDOM.serialize argument.
            var serializeOptions = options;
            if (options != null && options.ContainsKey("readiness"))
            {
                serializeOptions = new Dictionary<string, object>(options);
                serializeOptions.Remove("readiness");
            }
            var opts = JsonSerializer.Serialize(serializeOptions);
            string script = $"return PercyDOM.serialize({opts})";
            var domSnapshot = (Dictionary<string, object>)driver.ExecuteScript(script);
            domSnapshot["cookies"] = cookies;
            if (readinessDiagnostics != null)
            {
                domSnapshot["readiness_diagnostics"] = readinessDiagnostics;
            }

            // Process CORS iframes when DOM script is available. Uses the
            // nested ProcessFrameTree pipeline so we capture multi-level
            // cross-origin nesting, with cycle and depth guards, plus
            // data-percy-ignore / ignoreIframeSelectors filtering.
            if (!string.IsNullOrEmpty(domJs))
            {
                try
                {
                    var ctx = new FrameTreeContext
                    {
                        MaxFrameDepth = ResolveMaxFrameDepth(options),
                        IgnoreSelectors = ResolveIgnoreSelectors(options),
                        SerializeOptions = options != null
                            ? new Dictionary<string, object>(options)
                            : new Dictionary<string, object>(),
                        DomJs = domJs!
                    };
                    string pageUrl = driver.Url ?? "";
                    var corsIframes = CaptureCorsIframes(driver, pageUrl, ctx);
                    if (corsIframes.Count > 0)
                        domSnapshot["corsIframes"] = corsIframes;
                }
                catch (Exception e)
                {
                    Log($"Failed to process cross-origin iframes: {e.Message}", "debug");
                }
            }

            return domSnapshot;
        }

        private static bool IsChromeBrowser(WebDriver driver)
        {
            if (driver is ChromeDriver)
            {
                return true;
            }

            if (driver is IHasCapabilities hasCapabilities)
            {
                object? browserName = hasCapabilities.Capabilities?.GetCapability("browserName");
                return browserName?.ToString()?.Equals("chrome", StringComparison.OrdinalIgnoreCase) == true;
            }

            return false;
        }

        private static bool TryResizeWithCdp(WebDriver driver, int width, int height)
        {
            if (!IsChromeBrowser(driver))
            {
                return false;
            }

            MethodInfo? executeCdpMethod = driver.GetType().GetMethod("ExecuteCdpCommand", new[] { typeof(string), typeof(Dictionary<string, object>) });
            if (executeCdpMethod == null)
            {
                return false;
            }

            var commandParams = new Dictionary<string, object>
            {
                { "width", width },
                { "height", height },
                { "deviceScaleFactor", 1 },
                { "mobile", false }
            };

            executeCdpMethod.Invoke(driver, new object[] { "Emulation.setDeviceMetricsOverride", commandParams });
            return true;
        }

        private static void ChangeWindowDimensionAndWait(WebDriver driver, int width, int height, int resizeCount)
        {
            try
            {
                if (TryResizeWithCdp(driver, width, height))
                {
                    Log($"Attempting to resize using CDP for width {width} and height {height}", "debug");
                }
                else
                {
                    driver.Manage().Window.Size = new System.Drawing.Size(width, height);
                }
            }
            catch (Exception e)
            {
                Log($"Resizing using CDP failed, falling back to driver for width {width}: {e.Message}", "debug");
                driver.Manage().Window.Size = new System.Drawing.Size(width, height);
            }
            // Wait for window resize event using WebDriverWait
            try
            {
                WebDriverWait wait = new WebDriverWait(driver, TimeSpan.FromSeconds(1));
                wait.Until(d => (long)((IJavaScriptExecutor)d).ExecuteScript("return window.resizeCount") == resizeCount);
            }
            catch (WebDriverTimeoutException)
            {
                Log($"Timed out waiting for window resize event for width {width}", "debug");
            }
        }

        private class ResponsiveWidth
        {
            public int width { get; set; }
            public int? height { get; set; }
        }
        private static List<ResponsiveWidth> GetResponsiveWidths(List<int>? widths = null)
        {
            widths ??= new List<int>();

            try
            {
                string queryParam = widths.Count > 0 ? $"?widths={string.Join(",", widths)}" : "";
                dynamic res = Request($"/percy/widths-config{queryParam}");
                var data = JsonSerializer.Deserialize<JsonElement>(res.content);

                if (!data.TryGetProperty("widths", out JsonElement widthsElement) || widthsElement.ValueKind != JsonValueKind.Array)
                {
                    Log("Update Percy CLI to the latest version to use responsiveSnapshotCapture", "error");
                    throw new Exception("Update Percy CLI to the latest version to use responsiveSnapshotCapture");
                }

                return widthsElement.EnumerateArray().Select(widthItem =>
                {
                    if (widthItem.ValueKind == JsonValueKind.Number)
                    {
                        return new ResponsiveWidth { width = widthItem.GetInt32() };
                    }

                    int width = widthItem.GetProperty("width").GetInt32();
                    int? height = null;
                    if (widthItem.TryGetProperty("height", out JsonElement heightElement) && heightElement.ValueKind == JsonValueKind.Number)
                    {
                        height = heightElement.GetInt32();
                    }

                    return new ResponsiveWidth { width = width, height = height };
                }).ToList();
            }
            catch (Exception error)
            {
                Log($"Failed to get responsive widths: {error}", "debug");
                throw new Exception("Update Percy CLI to the latest version to use responsiveSnapshotCapture", error);
            }
        }
        private static int ResolveResponsiveTargetHeight(WebDriver driver, Dictionary<string, object> options, int currentHeight)
        {
            if (!ResponsiveCaptureMinHeight)
            {
                Log($"PERCY_RESPONSIVE_CAPTURE_MIN_HEIGHT is disabled, using current window height: {currentHeight}", "debug");
                return currentHeight;
            }

            int? minHeight = ResolveConfiguredMinHeight(options);
            if (minHeight == null)
            {
                Log($"minHeight not found in options or cliConfig, using current window height: {currentHeight}", "debug");
                return currentHeight;
            }

            Log($"Using minHeight: {minHeight.Value} as target height", "debug");
            return minHeight.Value;
        }

        private static int? ResolveConfiguredMinHeight(Dictionary<string, object> options)
        {
            object? minHeightObj = null;
            
            if (options != null && options.ContainsKey("minHeight"))
            {
                minHeightObj = options["minHeight"];
            }
            else if (cliConfig != null)
            {
                try
                {
                    JsonElement config = (JsonElement)cliConfig;
                    if (config.TryGetProperty("snapshot", out JsonElement snapshotElement))
                    {
                        if (snapshotElement.TryGetProperty("minHeight", out JsonElement minHeightElement))
                        {
                            minHeightObj = minHeightElement.GetInt32();
                        }
                    }
                }
                catch (Exception e)
                {
                    Log($"Error reading minHeight from cliConfig: {e.Message}", "debug");
                    return null;
                }
            }

            if (minHeightObj == null)
            {
                return null;
            }

            try
            {
                if (minHeightObj is int intValue)
                {
                    return intValue;
                }
                int? parsed = MinHeightParser(minHeightObj.ToString());
                if (parsed.HasValue)
                {
                    return parsed.Value;
                }
            }
            catch (FormatException e)
            {
                Log($"Invalid minHeight value {minHeightObj}; expected integer, using current window height instead. {e.Message}", "debug");
                return null;
            }

            return null;
        }

        public static List<Dictionary<string, object>> CaptureResponsiveDom(WebDriver driver, object cookies, Dictionary<string, object> options)
        {
            List<int> widths = options != null && options.ContainsKey("widths") ? (List<int>)options["widths"] : new List<int>();
            List<ResponsiveWidth> widthHeights = GetResponsiveWidths(widths);

            var domSnapshots = new List<Dictionary<string, object>>();

            var windowSize = driver.Manage().Window.Size;
            int currentWidth = windowSize.Width;
            int currentHeight = windowSize.Height;
            int lastWindowWidth = currentWidth;
            int resizeCount = 0;
            int sleepTime = 0;
            driver.ExecuteScript("PercyDOM.waitForResize()");
            int targetHeight = ResolveResponsiveTargetHeight(driver, options, currentHeight);

             string dom = GetPercyDOM();

            foreach (ResponsiveWidth widthHeight in widthHeights)
            {
                int width = widthHeight.width;
                int? height = widthHeight.height;
                int heightForWidth = height.HasValue ? height.Value : targetHeight;

                if (lastWindowWidth != width) {
                    resizeCount++;
                    ChangeWindowDimensionAndWait(driver, width, heightForWidth, resizeCount);
                    lastWindowWidth = width;
                }

                if (ResponsiveCaptureReloadPage)
                {
                    try
                    {
                        driver.Navigate().Refresh();
                        if ((bool)driver.ExecuteScript("return !!window.PercyDOM") == false)
                        {
                            driver.ExecuteScript(GetPercyDOM());
                        }
                        // Re-prime the closed shadow root WeakMap — page reload
                        // creates a fresh document and the previous map is gone.
                        ExposeClosedShadowRoots(driver);
                        driver.ExecuteScript("PercyDOM.waitForResize()");
                        resizeCount = 0;
                    }
                    catch (Exception error)
                    {
                        Log($"Page reload failed during responsive capture for width {width}: {error.Message}", "debug");
                    }
                }
                if (Int32.TryParse(ResponsiveCaptureSleepTime, out sleepTime))
                    Thread.Sleep(sleepTime * 1000);

                var domSnapshot =  getSerializedDom(driver, cookies, options, dom);
                domSnapshot["width"] = width;
                domSnapshots.Add(domSnapshot);
            }

            ChangeWindowDimensionAndWait(driver, currentWidth, currentHeight, resizeCount + 1);

            return domSnapshots;
        }

        private static Dictionary<string, object> MergeSnapshotOptions(Dictionary<string, object>? options)
        {
            var merged = new Dictionary<string, object>();
            if (cliConfig != null)
            {
                try
                {
                    JsonElement config = (JsonElement)cliConfig;
                    if (config.TryGetProperty("snapshot", out JsonElement snapshotElement) &&
                        snapshotElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty prop in snapshotElement.EnumerateObject())
                        {
                            // Recursively convert config values so nested JSON
                            // objects become Dictionary<string, object> and can be
                            // deep-merged with per-call options below.
                            var converted = JsonElementToObjectDeep(prop.Value);
                            if (converted != null)
                                merged[prop.Name] = converted;
                        }
                    }
                }
                catch (Exception) { }
            }
            if (options != null)
            {
                // Deep-merge: nested objects merge recursively (per-call wins at
                // leaves), arrays/scalars replace. Matches the JS sdk-utils fix.
                merged = DeepMerge(merged, options);
            }
            return merged;
        }

        // Recursively converts a JSON element into plain CLR objects:
        // Object -> Dictionary<string, object> (recursive),
        // Array  -> List<object> (recursive),
        // primitives -> bool / int / double / string.
        private static object? JsonElementToObjectDeep(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    var dict = new Dictionary<string, object>();
                    foreach (JsonProperty prop in el.EnumerateObject())
                    {
                        var converted = JsonElementToObjectDeep(prop.Value);
                        if (converted != null)
                            dict[prop.Name] = converted;
                    }
                    return dict;
                case JsonValueKind.Array:
                    var items = el.EnumerateArray().ToList();
                    // All-integer arrays (e.g. config `widths`) must stay List<int> so
                    // downstream consumers like CaptureResponsiveDom can use them directly.
                    if (items.Count > 0 && items.All(i => i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out _)))
                        return items.Select(i => i.GetInt32()).ToList();
                    var list = new List<object>();
                    foreach (JsonElement item in items)
                    {
                        var converted = JsonElementToObjectDeep(item);
                        if (converted != null)
                            list.Add(converted);
                    }
                    return list;
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Number:
                    return el.TryGetInt32(out int intVal) ? (object)intVal : el.GetDouble();
                case JsonValueKind.String:
                    return el.GetString();
                default:
                    return null;
            }
        }

        // Deep-merges override into a copy of baseDict: when a key exists in both
        // and both values are Dictionary<string, object>, recurse; otherwise the
        // override value wins (arrays and scalars replace).
        private static Dictionary<string, object> DeepMerge(
            Dictionary<string, object> baseDict, Dictionary<string, object> overrideDict)
        {
            var result = new Dictionary<string, object>(baseDict);
            foreach (var kvp in overrideDict)
            {
                if (result.TryGetValue(kvp.Key, out var existing) &&
                    existing is Dictionary<string, object> existingDict &&
                    kvp.Value is Dictionary<string, object> overrideNested)
                {
                    result[kvp.Key] = DeepMerge(existingDict, overrideNested);
                }
                else
                {
                    result[kvp.Key] = kvp.Value;
                }
            }
            return result;
        }

        private static bool isResponsiveSnapshotCapture(Dictionary<string, object>? options)
        {
            if (cliConfig == null) return false;

            try
            {
                JsonElement config = (JsonElement) cliConfig;
                if (config.TryGetProperty("percy", out JsonElement percyElement) &&
                    percyElement.TryGetProperty("deferUploads", out JsonElement deferUploadsProperty) &&
                    deferUploadsProperty.GetBoolean())
                {
                    return false;
                }

                if (options != null && options.ContainsKey("responsiveSnapshotCapture") && (bool)options["responsiveSnapshotCapture"])
                    return true;

                if (config.TryGetProperty("snapshot", out JsonElement snapshotElement) &&
                    snapshotElement.TryGetProperty("responsiveSnapshotCapture", out JsonElement responsiveElement))
                {
                    return responsiveElement.GetBoolean();
                }

                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public class Options : Dictionary<string, object> {}

        public static JObject? Snapshot(
            WebDriver driver, string name,
            Dictionary<string, object>? options = null)
        {
            if (!Enabled()) return null;
            if (CurrentSessionType() == "automate")
                throw new Exception("Invalid function call - Snapshot(). Please use Screenshot() function while using Percy with Automate. For more information on usage of Screenshot, refer https://www.browserstack.com/docs/percy/integrate/functional-and-visual");

            try
            {
                if ((bool) driver.ExecuteScript("return !!window.PercyDOM") == false)
                    driver.ExecuteScript(GetPercyDOM());

                // CORS iframe serialisation needs the DOM script
                string dom = GetPercyDOM();

                // Expose closed shadow roots via CDP before serializing so
                // PercyDOM.serialize() can pick them up through the WeakMap.
                // Non-Chrome browsers and missing ExecuteCdpCommand are no-ops.
                ExposeClosedShadowRoots(driver);

                // Merge .percy.yml config options with snapshot options (snapshot options take priority)
                var mergedOptions = MergeSnapshotOptions(options);

                var cookies = driver.Manage().Cookies.AllCookies;
                dynamic domSnapshot = null;

                if (isResponsiveSnapshotCapture(mergedOptions)) {
                    domSnapshot = CaptureResponsiveDom(driver, cookies, mergedOptions);
                } else {
                    domSnapshot = getSerializedDom(driver, cookies, mergedOptions, dom);
                }

                Options snapshotOptions = new Options {
                    { "clientInfo", CLIENT_INFO },
                    { "environmentInfo", ENVIRONMENT_INFO },
                    { "domSnapshot", domSnapshot },
                    { "url", driver.ExecuteScript("return document.URL") },
                    { "name", name }
                };

                if (options != null)
                    foreach (KeyValuePair<string, object> o in options)
                    {
                        // `readiness` is SDK-local — the CLI already has it via
                        // healthcheck. Strip from POST body so we don't round-
                        // trip and we stay forward-compatible with future
                        // CLI-side validators.
                        if (o.Key == "readiness") continue;
                        snapshotOptions.Add(o.Key, o.Value);
                    }

                dynamic res = Request("/percy/snapshot", snapshotOptions);
                dynamic data = JsonSerializer.Deserialize<object>(res.content);

                if (data.GetProperty("success").GetBoolean() != true)
                    throw new Exception(data.GetProperty("error").GetString());
                if (data.TryGetProperty("data", out JsonElement results)) {
                    return JObject.Parse(results.GetRawText());
                }
                return null;
            }
            catch(Exception error)
            {
                Log($"Could not take DOM snapshot \"{name}\"");
                Log(error);
                return null;
            }
        }

        public static JObject? Screenshot(WebDriver driver, string name, Dictionary<string, object>? options = null)
        {
            PercyDriver percyDriver = new PercyDriver(driver);
            return percyDriver.Screenshot(name, options);
        }

        public static JObject? Screenshot(
            PercyDriver percyDriver, string name,
            Dictionary<string, object>? options = null)
        {
            if(!Enabled()) return null;
            if (CurrentSessionType() != "automate")
                throw new Exception("Invalid function call - Screenshot(). Please use Snapshot() function for taking screenshot. Screenshot() should be used only while using Percy with Automate. For more information on usage of PercySnapshot(), refer doc for your language https://www.browserstack.com/docs/percy/integrate/overview");
            try
            {
                Dictionary<string, object> receivedPayload = percyDriver.getPayload();
                Options screenshotOptions = new Options {};

                screenshotOptions.Add("snapshotName", name);
                foreach (KeyValuePair<string, object> o in receivedPayload)
                {
                    if(o.Key == "capabilities")
                    {
                        var capabilitiesString = JsonSerializer.Serialize(o.Value);
                        var capabilitiesJson = JObject.Parse(capabilitiesString);
                        screenshotOptions.Add(o.Key, capabilitiesJson);
                    } else
                    {
                        screenshotOptions.Add(o.Key, o.Value);
                    }
                }

                if(options != null) {
                    Dictionary<string, object> userOptions = options.ToDictionary(kv => kv.Key, kv => kv.Value);

                    if (userOptions.ContainsKey(ignoreElementAltKey)) {
                        userOptions[ignoreElementKey] = userOptions[ignoreElementAltKey];
                        userOptions.Remove(ignoreElementAltKey);
                    }

                    if (userOptions.ContainsKey(considerElementAltKey)) {
                        userOptions[considerElementKey] = userOptions[considerElementAltKey];
                        userOptions.Remove(considerElementAltKey);
                    }

                    if(userOptions.ContainsKey(ignoreElementKey)) {
                        List<IWebElement>? ignoreElements = userOptions[ignoreElementKey] as List<IWebElement>;

                        if(ignoreElements != null)
                        {
                            List<string> elementIds = percyDriver.GetElementIdFromElements(ignoreElements);
                            userOptions.Remove(ignoreElementKey);
                            userOptions["ignore_region_elements"] = elementIds;
                        }
                    }

                    if(userOptions.ContainsKey(considerElementKey)) {
                        List<IWebElement>? considerElements = userOptions[considerElementKey] as List<IWebElement>;

                        if(considerElements != null)
                        {
                            List<string> elementIds = percyDriver.GetElementIdFromElements(considerElements);
                            userOptions.Remove(considerElementKey);
                            userOptions["consider_region_elements"] = elementIds;
                        }
                    }
                    screenshotOptions.Add("options", userOptions);
                }

                dynamic res = Request("/percy/automateScreenshot", JObject.FromObject(screenshotOptions), true);
                dynamic data = JsonSerializer.Deserialize<object>(res.content);
                if (data.GetProperty("success").GetBoolean() != true)
                    throw new Exception(data.GetProperty("error").GetString());

                if (data.TryGetProperty("data", out JsonElement results)) {
                    return JObject.Parse(results.GetRawText());
                }
                return null;
            }
            catch(Exception error)
            {
                Log($"Could not take Percy Screenshot \"{name}\"");
                Log(error);
                return null;
            }
        }

        public static JObject? Snapshot(WebDriver driver, string name, object opts)
        {
            Options options = new Options();

            foreach (PropertyDescriptor prop in TypeDescriptor.GetProperties(opts))
                options.Add(prop.Name, prop.GetValue(opts));

            return Snapshot(driver, name, options);
        }

        public static JObject? Screenshot(WebDriver driver, string name, object opts) {
            Options options = new Options();
            
            foreach (PropertyDescriptor prop in TypeDescriptor.GetProperties(opts))
                options.Add(prop.Name, prop.GetValue(opts));
            
            return Screenshot(driver, name, options);
        }

        // Takes a PDF document and returns one Percy snapshot per page.
        //
        // Reaches the CLI's /percy/pdf/snapshot endpoint, which rasterizes the
        // document and fans out to `<name> | Page N` snapshots. No WebDriver is
        // involved: a PDF is bytes, not a rendered page, so this deliberately
        // does NOT take a driver and does not serialize any DOM.
        //
        // The document travels as base64 inside the ordinary JSON body, so this
        // reuses the same Request() helper as Snapshot() -- no multipart, no
        // streaming, nothing new in the HTTP layer.
        //
        // With options["sync"] = true the CLI blocks until every page has been
        // compared and the returned JObject carries a "pages" array, one entry
        // per page, each with its own "diff-info". The response is always a JSON
        // object (never a bare array) precisely so JObject.Parse works here.
        //
        // Returns null when Percy is disabled or the call fails, matching
        // Snapshot()'s contract -- callers assert on the result, they are not
        // handed an exception.
        public static JObject? PdfSnapshot(
            string name, byte[] pdf,
            Dictionary<string, object>? options = null)
        {
            if (!Enabled()) return null;

            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("A snapshot name is required", nameof(name));
            if (pdf == null || pdf.Length == 0)
                throw new ArgumentException("PDF data is required", nameof(pdf));

            try
            {
                Options pdfOptions = new Options {
                    { "clientInfo", CLIENT_INFO },
                    { "environmentInfo", ENVIRONMENT_INFO },
                    { "name", name },
                    { "pdf", new Dictionary<string, object> {
                        { "content", Convert.ToBase64String(pdf) }
                    }}
                };

                if (options != null)
                    foreach (KeyValuePair<string, object> o in options)
                    {
                        // `pdf` is built above from the byte[] argument; a
                        // caller-supplied one would silently win over it.
                        if (o.Key == "pdf") continue;
                        pdfOptions[o.Key] = o.Value;
                    }

                dynamic res = Request("/percy/pdf/snapshot", pdfOptions);
                dynamic data = JsonSerializer.Deserialize<object>(res.content);

                if (data.GetProperty("success").GetBoolean() != true)
                    throw new Exception(data.GetProperty("error").GetString());
                if (data.TryGetProperty("data", out JsonElement results)) {
                    return JObject.Parse(results.GetRawText());
                }
                return null;
            }
            catch (Exception error)
            {
                Log($"Could not take PDF snapshot \"{name}\"");
                Log(error);
                return null;
            }
        }

        // Convenience overload taking an anonymous object for options, matching
        // the Snapshot(driver, name, object opts) shape.
        public static JObject? PdfSnapshot(string name, byte[] pdf, object opts)
        {
            Options options = new Options();

            foreach (PropertyDescriptor prop in TypeDescriptor.GetProperties(opts))
                options.Add(prop.Name, prop.GetValue(opts));

            return PdfSnapshot(name, pdf, options);
        }

        public static void ResetInternalCaches()
        {
            lock (_stateLock)
            {
                _cacheGen++;
                _enabled = null;
                _dom = null;
                sessionType = null;
                eligibleWidths = null;
                cliConfig = null;
            }
            // Restore the test-flippable env mirrors and parse seam to their
            // env-derived defaults so per-test overrides cannot leak. In
            // production this is a no-op reassignment to the same values.
            DebugEnabled = DEBUG;
            ResponsiveCaptureMinHeight = PERCY_RESPONSIVE_CAPTURE_MIN_HEIGHT;
            ResponsiveCaptureReloadPage = PERCY_RESPONSIVE_CAPTURE_RELOAD_PAGE;
            ResponsiveCaptureSleepTime = RESPONSIVE_CAPTURE_SLEEP_TIME;
            MinHeightParser = DefaultMinHeightParser;
        }
    }

    [System.AttributeUsage(System.AttributeTargets.Assembly, Inherited = false, AllowMultiple = false)]
    sealed class ClientInfoAttribute : System.Attribute
    {
        public string ClientInfo { get; }
        public ClientInfoAttribute(string info)
        {
            this.ClientInfo = info;
        }
    }
}
