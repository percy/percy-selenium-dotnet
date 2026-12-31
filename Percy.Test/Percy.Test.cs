using Xunit;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenQA.Selenium.Firefox;
using WebDriverManager;
using WebDriverManager.DriverConfigs.Impl;

namespace PercyIO.Selenium.Tests
{
    public class TestsFixture : IDisposable
    {
        public readonly FirefoxDriver driver;

        public TestsFixture ()
        {
            new DriverManager().SetUpDriver(new FirefoxConfig());
            FirefoxOptions options = new FirefoxOptions();
            options.LogLevel = FirefoxDriverLogLevel.Fatal;
            options.AddArgument("--headless");

            driver = new FirefoxDriver(options);
            Percy.setHttpClient(new HttpClient());
        }

        public void Dispose()
        {
            driver.Quit();
        }
    }

    [Collection("HttpClientStateSerial")]
    public class UnitTests : IClassFixture<TestsFixture>
    {
        public readonly FirefoxDriver driver;
        private readonly StringWriter _stdout;

        public UnitTests(TestsFixture fixture)
        {
            _stdout = new StringWriter();
            Console.SetOut(_stdout);

            driver = fixture.driver;
            driver.Navigate().GoToUrl($"{Percy.CLI_API}/test/snapshot");

            Percy.ResetInternalCaches();
            Request("/test/api/config", new { config = new List<int> {375, 1280}, mobile = new List<int> {} });
            Request("/test/api/reset");
        }

        public string Stdout()
        {
            return Regex.Replace(_stdout.ToString(), @"\e\[(\d+;)*(\d+)?[ABCDHJKfmsu]", "");
        }

        private static HttpClient _http = new HttpClient();
        public static JsonElement Request(string endpoint, object? payload = null)
        {
            StringContent? body = payload == null ? null : new StringContent(
                JsonSerializer.Serialize(payload).ToString(), Encoding.UTF8, "application/json");
            Task<HttpResponseMessage> apiTask = body != null
                ? _http.PostAsync($"{Percy.CLI_API}{endpoint}", body)
                : _http.GetAsync($"{Percy.CLI_API}{endpoint}");
            apiTask.Wait();

            HttpResponseMessage response = apiTask.Result;
            response.EnsureSuccessStatusCode();

            Task<string> contentTask = response.Content.ReadAsStringAsync();
            contentTask.Wait();

            return JsonSerializer.Deserialize<JsonElement>(contentTask.Result);
        }

        private static void AssertLogs(List<string> expected, List<string> logs) {
            foreach (int i in expected.Select((v, i) => i)) {
                if (Regex.IsMatch(expected[i], @".*userAgent.*")) {
                    Assert.Matches(expected[i], logs[i]);
                    continue;    
                }
                Assert.Equal(expected[i], logs[i]);
            }
        }

        private static readonly HashSet<string> _essentialConfigPrefixes = new HashSet<string> {
            "- url:", "- widths:", "- minHeight:", "- enableJavaScript:", "- cliEnableJavaScript:",
            "- disableShadowDOM:", "- forceShadowAsLightDOM:",
            "- discovery.allowedHostnames:", "- discovery.captureMockedServiceWorker:",
            "- clientInfo:", "- environmentInfo:",
            "- domSnapshot:", "- domSnapshot.", "- reload:", "- responsiveSnapshots:"
        };
        private static bool IsEssentialLog(string msg) {
            // Always drop SDK version check banners and memory dumps
            if (msg.Contains("SDK Version Check") || msg.Contains("\"cores\":") || msg.Contains("memoryInfo"))
                return false;
            // Drop CLI-side readiness gate logs ("Readiness passed in 321ms ...",
            // "- readiness.preset:", "- readiness_diagnostics:", etc.) so 
            // changes don't perturb existing per-snapshot log assertions.
            if (msg.StartsWith("Readiness ") || msg.Contains("readiness"))
                return false;
            // For "- key: value" config lines keep only the essential known set
            if (Regex.IsMatch(msg, @"^- [a-zA-Z.]+: "))
                return _essentialConfigPrefixes.Any(p => msg.StartsWith(p));
            return true;  // narrative lines: Received snapshot, Snapshot found, ---------, errors, etc.
        }

        [Fact]
        public void DisablesSnapshotsWhenHealthcheckFails()
        {
            Request("/test/api/disconnect", "/percy/healthcheck");

            Percy.Snapshot(driver, "Snapshot 1");
            Percy.Snapshot(driver, "Snapshot 2");

            Assert.Equal("[percy] Percy is not running, disabling snapshots\n", Stdout());
        }

        [Fact]
        public void DisablesSnapshotsWhenHealthcheckVersionIsMissing()
        {
            Request("/test/api/version", false);

            Percy.Snapshot(driver, "Snapshot 1");
            Percy.Snapshot(driver, "Snapshot 2");

            Assert.Equal(
                "[percy] You may be using @percy/agent " +
                "which is no longer supported by this SDK. " +
                "Please uninstall @percy/agent and install @percy/cli instead. " +
                "https://www.browserstack.com/docs/percy/migration/migrate-to-cli\n",
                Stdout()
            );
        }

        [Fact]
        public void DisablesSnapshotsWhenHealthcheckVersionIsUnsupported()
        {
            Request("/test/api/version", "0.0.1");

            Percy.Snapshot(driver, "Snapshot 1");
            Percy.Snapshot(driver, "Snapshot 2");

            Assert.Equal(
                "[percy] Unsupported Percy CLI version, 0.0.1. " +
                "This SDK supports Percy CLI 1.x and 2.x. " +
                "Update the Percy SDK or CLI. Snapshots are disabled.\n",
                Stdout()
            );
        }

        [Fact]
        public void PostsSnapshotsWhenCliReportsVersion2()
        {
            Request("/test/api/version", "2.0.0");

            Percy.Snapshot(driver, "Snapshot 1");

            Assert.DoesNotContain("Unsupported Percy CLI version", Stdout());
            Assert.Contains("Snapshot found: Snapshot 1", Request("/test/logs").ToString());
        }

        [Fact]
        public void PostsSnapshotsToLocalPercyServer()
        {
            Percy.Snapshot(driver, "Snapshot 1");
            Percy.Snapshot(driver, "Snapshot 2", new {
                    enableJavaScript = true
                });
            Percy.Snapshot(driver, "Snapshot 3", new Percy.Options {
                { "enableJavaScript", true }
                });

            JsonElement data = Request("/test/logs");
            List<string> logs = new List<string>();

            foreach (JsonElement log in data.GetProperty("logs").EnumerateArray())
            {
                string? msg = log.GetProperty("message").GetString();
                if (msg == null || !IsEssentialLog(msg) || msg.Contains("---------") || msg.Contains("queued"))
                    continue;
                logs.Add(msg);
            }

            List<string> expected = new List<string> {
                "Received snapshot: Snapshot 1",
                "- url: http://localhost:5338/test/snapshot",
                "- widths: 375px, 1280px",
                "- minHeight: 1024px",
                "- enableJavaScript: false",
                "- cliEnableJavaScript: true",
                "- disableShadowDOM: false",
                "- forceShadowAsLightDOM: false",
                "- discovery.allowedHostnames: localhost",
                "- discovery.captureMockedServiceWorker: false",
                $"- clientInfo: {Percy.CLIENT_INFO}",
                $"- environmentInfo: {Percy.ENVIRONMENT_INFO}",
                "- domSnapshot: true",
                @"- domSnapshot\.userAgent: Mozilla\/5\.0 \(.*\) Gecko\/\d{8} Firefox\/\d+\.\d+",
                "Snapshot found: Snapshot 1",
                "Received snapshot: Snapshot 2",
                "- url: http://localhost:5338/test/snapshot",
                "- widths: 375px, 1280px",
                "- minHeight: 1024px",
                "- enableJavaScript: true",
                "- cliEnableJavaScript: true",
                "- disableShadowDOM: false",
                "- forceShadowAsLightDOM: false",
                "- discovery.allowedHostnames: localhost",
                "- discovery.captureMockedServiceWorker: false",
                $"- clientInfo: {Percy.CLIENT_INFO}",
                $"- environmentInfo: {Percy.ENVIRONMENT_INFO}",
                "- domSnapshot: true",
                @"- domSnapshot\.userAgent: Mozilla\/5\.0 \(.*\) Gecko\/\d{8} Firefox\/\d+\.\d+",
                "Snapshot found: Snapshot 2",
                "Received snapshot: Snapshot 3",
                "- url: http://localhost:5338/test/snapshot",
                "- widths: 375px, 1280px",
                "- minHeight: 1024px",
                "- enableJavaScript: true",
                "- cliEnableJavaScript: true",
                "- disableShadowDOM: false",
                "- forceShadowAsLightDOM: false",
                "- discovery.allowedHostnames: localhost",
                "- discovery.captureMockedServiceWorker: false",
                $"- clientInfo: {Percy.CLIENT_INFO}",
                $"- environmentInfo: {Percy.ENVIRONMENT_INFO}",
                "- domSnapshot: true",
                @"- domSnapshot\.userAgent: Mozilla\/5\.0 \(.*\) Gecko\/\d{8} Firefox\/\d+\.\d+",
                "Snapshot found: Snapshot 3",
            };

            AssertLogs(expected, logs);
        }

        [Fact]
        public void PostsSnapshotWithSync()
        {
            Percy.Snapshot(driver, "Snapshot 1", new {
                    sync = true
                });

            JsonElement data = Request("/test/logs");
            List<string> logs = new List<string>();

            foreach (JsonElement log in data.GetProperty("logs").EnumerateArray())
            {
                string? msg = log.GetProperty("message").GetString();
                if (msg == null || !IsEssentialLog(msg))
                    continue;
                logs.Add(msg);
            }
            List<string> expected = new List<string> {
                "---------",
                "Received snapshot: Snapshot 1",
                "- url: http://localhost:5338/test/snapshot",
                "- widths: 375px, 1280px",
                "- minHeight: 1024px",
                "- enableJavaScript: false",
                "- cliEnableJavaScript: true",
                "- disableShadowDOM: false",
                "- forceShadowAsLightDOM: false",
                "- discovery.allowedHostnames: localhost",
                "- discovery.captureMockedServiceWorker: false",
                $"- clientInfo: {Percy.CLIENT_INFO}",
                $"- environmentInfo: {Percy.ENVIRONMENT_INFO}",
                "- domSnapshot: true",
                @"- domSnapshot\.userAgent: Mozilla\/5\.0 \(.*\) Gecko\/\d{8} Firefox\/\d+\.\d+",
                "The Synchronous CLI functionality is not compatible with skipUploads option.",
                "Snapshot found: Snapshot 1",
            };

            AssertLogs(expected, logs);
        }

        [Fact]
         public void PostsResponsiveSnapshotWithPerWidthHeights()
         {
             Percy.Snapshot(driver, "Responsive snapshot with heights", new
             {
                 responsiveSnapshots = new[]
                 {
                     new { width = 375, height = 667 },
                     new { width = 1280, height = 720 }
                 },
                 reload = false,
                 minHeight = 0
             });
             JsonElement data = Request("/test/logs");
             List<string> logs = new List<string>();
             foreach (JsonElement log in data.GetProperty("logs").EnumerateArray())
             {
                 string? msg = log.GetProperty("message").GetString();
                 if (msg != null && !msg.Contains("\"cores\":"))
                     logs.Add(msg);
             }
             Assert.Contains("Received snapshot: Responsive snapshot with heights", logs);
             // CLI treats unknown option 'reload' as "unknown property" — not a resolved value
             Assert.Contains("- reload: unknown property", logs);
             // minHeight: 0 is invalid (CLI requires >= 10), so CLI emits a validation error
             Assert.Contains("- minHeight: must be >= 10", logs);
         }
         [Fact]
         public void PostsResponsiveSnapshotWithReloadAndCustomMinHeight()
         {
             Percy.Snapshot(driver, "Responsive snapshot reload", new
             {
                 responsiveSnapshots = new[]
                 {
                     new { width = 375, height = 800 },
                     new { width = 1280, height = 900 }
                 },
                 reload = true,
                 minHeight = 2000
             });
             JsonElement data = Request("/test/logs");
             List<string> logs = new List<string>();
             foreach (JsonElement log in data.GetProperty("logs").EnumerateArray())
             {
                 string? msg = log.GetProperty("message").GetString();
                 if (msg != null && !msg.Contains("\"cores\":"))
                     logs.Add(msg);
             }
             Assert.Contains("Received snapshot: Responsive snapshot reload", logs);
             // CLI treats unknown option 'reload' as "unknown property" — not a resolved value
             Assert.Contains("- reload: unknown property", logs);
             Assert.Contains("- minHeight: 2000px", logs);
         }

        [Fact]
        public void HandlesExceptionsDuringSnapshot()
        {
            Request("/test/api/error", "/percy/snapshot");

            Percy.Snapshot(driver, "Snapshot 1");

            Assert.Contains(
                "[percy] Could not take DOM snapshot \"Snapshot 1\"\n" +
                "[percy] System.Net.Http.HttpRequestException:",
                Stdout()
            );
        }

        [Fact]
        public void PostSnapshotThrowExceptionWithAutomate()
        {
            Func<bool> oldEnabledFn = Percy.Enabled;
            Percy.Enabled = () => true;
            Percy.setSessionType("automate");
            try {
                Percy.Snapshot(driver, "Snapshot 1");
                Assert.Fail("Exception not raised");
            } catch (Exception error) {
                Assert.Equal("Invalid function call - Snapshot(). Please use Screenshot() function while using Percy with Automate. For more information on usage of Screenshot, refer https://www.browserstack.com/docs/percy/integrate/functional-and-visual", error.Message);
            }
            Percy.Enabled = oldEnabledFn;
        }

        // --- Readiness gate --------------------------------------

        [Fact]
        public void PostsSnapshotWithReadinessEnabled()
        {
            // preset=balanced → SDK calls PercyDOM.waitForReady via ExecuteAsyncScript
            // before serialize. Snapshot still posts normally regardless of whether
            // the connected CLI exposes waitForReady (typeof guard in the script).
            Percy.Snapshot(driver, "readiness-balanced", new {
                readiness = new { preset = "balanced" }
            });

            JsonElement data = Request("/test/logs");
            List<string> logs = new List<string>();
            foreach (JsonElement log in data.GetProperty("logs").EnumerateArray())
            {
                string? msg = log.GetProperty("message").GetString();
                if (msg != null) logs.Add(msg);
            }
            Assert.Contains("Received snapshot: readiness-balanced", logs);
        }

        [Fact]
        public void PostsSnapshotWithReadinessDisabled()
        {
            // preset=disabled → SDK skips the ExecuteAsyncScript. Snapshot still posts.
            Percy.Snapshot(driver, "readiness-disabled", new {
                readiness = new { preset = "disabled" }
            });

            JsonElement data = Request("/test/logs");
            List<string> logs = new List<string>();
            foreach (JsonElement log in data.GetProperty("logs").EnumerateArray())
            {
                string? msg = log.GetProperty("message").GetString();
                if (msg != null) logs.Add(msg);
            }
            Assert.Contains("Received snapshot: readiness-disabled", logs);
        }
    }

    // Verifies the .percy.yml config (cliConfig.snapshot) <-> per-snapshot
    // option merge that Percy.Snapshot performs (MergeSnapshotOptions) before
    // handing the result to PercyDOM.serialize. Two precedence rules:
    //
    //   - config seeds the merge: a config-only key (enableJavaScript) is
    //     inherited into the merged options, AND
    //   - per-call overlays config: a key present in BOTH config and the
    //     per-snapshot call (percyCSS) is won by the per-snapshot value.
    //
    // MergeSnapshotOptions is the single source of truth for what reaches
    // PercyDOM.serialize, and Selenium 4's WebDriver is not mockable (no public
    // parameterless ctor, the ctor starts a real session, and ExecuteScript /
    // Manage / Url are non-virtual). So we exercise the merge directly through
    // its private static surface via reflection — fully deterministic, no
    // browser and no CLI server required.
    public class MergePrecedenceTests
    {
        private static Dictionary<string, object> InvokeMerge(
            JsonElement cliConfig, Dictionary<string, object>? perSnapshotOptions)
        {
            // Seed the SDK's cliConfig (internal setter, visible to Percy.Test).
            Percy.ResetInternalCaches();
            Percy.setCliConfig(cliConfig);

            MethodInfo merge = typeof(Percy).GetMethod(
                "MergeSnapshotOptions", BindingFlags.NonPublic | BindingFlags.Static)!;
            object? result = merge.Invoke(null, new object?[] { perSnapshotOptions });
            return (Dictionary<string, object>)result!;
        }

        [Fact]
        public void PerSnapshotOptionWinsOverConfigDuringMerge()
        {
            try
            {
                // .percy.yml config: enableJavaScript is config-only; percyCSS is
                // set here AND overridden per-snapshot to exercise the conflict.
                JsonElement cliConfig = JsonSerializer.Deserialize<JsonElement>(
                    "{\"snapshot\":{\"enableJavaScript\":true,\"percyCSS\":\"FROM_CONFIG\"}}");

                var perSnapshotOptions = new Dictionary<string, object>
                {
                    { "percyCSS", "FROM_CALL" }
                };

                Dictionary<string, object> merged = InvokeMerge(cliConfig, perSnapshotOptions);

                // Config seeds the merge: the config-only key is inherited.
                Assert.True(merged.ContainsKey("enableJavaScript"));
                Assert.Equal(true, merged["enableJavaScript"]);

                // Per-call overlays config: the per-snapshot value wins on conflict.
                Assert.Equal("FROM_CALL", merged["percyCSS"]);
            }
            finally
            {
                Percy.ResetInternalCaches();
            }
        }

        [Fact]
        public void NestedConfigObjectIsDeepMergedWithPerSnapshotOptions()
        {
            try
            {
                // .percy.yml config: nested discovery object with two leaves.
                JsonElement cliConfig = JsonSerializer.Deserialize<JsonElement>(
                    "{\"snapshot\":{\"discovery\":{\"networkIdleTimeout\":50,\"disableCache\":false}}}");

                // Per-snapshot call overrides only one leaf of the nested object.
                var perSnapshotOptions = new Dictionary<string, object>
                {
                    {
                        "discovery", new Dictionary<string, object>
                        {
                            { "disableCache", true }
                        }
                    }
                };

                Dictionary<string, object> merged = InvokeMerge(cliConfig, perSnapshotOptions);

                // Nested object is deep-merged, not replaced wholesale.
                Assert.True(merged.ContainsKey("discovery"));
                var discovery = Assert.IsType<Dictionary<string, object>>(merged["discovery"]);

                // Config-only leaf is preserved.
                Assert.Equal(50, discovery["networkIdleTimeout"]);

                // Per-call leaf wins at the leaf level.
                Assert.Equal(true, discovery["disableCache"]);
            }
            finally
            {
                Percy.ResetInternalCaches();
            }
        }
    }

    public class RegionTests
    {
        [Fact]
        public void CreateRegion_ShouldAssignPropertiesCorrectly()
        {
            // Arrange
            var customPadding = new Percy.Region.RegionPadding
            {
                top = 10,
                left = 5,
                right = 5,
                bottom = 10
            };
            
            var boundingBox = new Percy.Region.RegionBoundingBox
            {
                top = 0,
                left = 0,
                width = 100,
                height = 100
            };
            
            var diffSensitivity = 5;
            var imageIgnoreThreshold = 0.8;
            var carouselsEnabled = true;
            var algorithm = "intelliignore";
            var diffIgnoreThreshold = 0.5;
            
            // Act
            var region = Percy.CreateRegion(
                padding: customPadding,
                boundingBox: boundingBox,
                algorithm: algorithm,
                diffSensitivity: diffSensitivity,
                imageIgnoreThreshold: imageIgnoreThreshold,
                carouselsEnabled: carouselsEnabled,
                diffIgnoreThreshold: diffIgnoreThreshold
            );

            // Assert
            // Validate Padding
            Assert.NotNull(region.padding);
            Assert.Equal(customPadding.top, region.padding.top);
            Assert.Equal(customPadding.left, region.padding.left);
            Assert.Equal(customPadding.right, region.padding.right);
            Assert.Equal(customPadding.bottom, region.padding.bottom);
            
            // Validate ElementSelector
            Assert.NotNull(region.elementSelector);
            Assert.NotNull(region.elementSelector.boundingBox);
            Assert.Equal(boundingBox.top, region.elementSelector.boundingBox.top);
            Assert.Equal(boundingBox.left, region.elementSelector.boundingBox.left);
            Assert.Equal(boundingBox.width, region.elementSelector.boundingBox.width);
            Assert.Equal(boundingBox.height, region.elementSelector.boundingBox.height);
            
            // Validate Algorithm
            Assert.Equal(algorithm, region.algorithm);
            
            // Validate Configuration
            Assert.NotNull(region.configuration);
            Assert.Equal(diffSensitivity, region.configuration.diffSensitivity);
            Assert.Equal(imageIgnoreThreshold, region.configuration.imageIgnoreThreshold);
            Assert.Equal(carouselsEnabled, region.configuration.carouselsEnabled);
            
            // Validate Assertion
            Assert.NotNull(region.assertion);
            Assert.Equal(diffIgnoreThreshold, region.assertion.diffIgnoreThreshold);
        }
    }
}
