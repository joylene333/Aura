using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using FlowDesk.Agent.Linux;
using FlowDesk.Agent.Tools;
using FlowDesk.Contracts;
using Xunit.Abstractions;

namespace FlowDesk.Agent.Tests;

/// <summary>Needs AT-SPI (see <see cref="LinuxAccessibilityFactAttribute"/>) and FLOWDESK_BROWSER_PATH, a Chromium.</summary>
public sealed class LinuxBrowserAccessibilityFactAttribute : FactAttribute
{
    public LinuxBrowserAccessibilityFactAttribute()
    {
        Skip = new LinuxAccessibilityFactAttribute().Skip;
        var browser = Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH");
        if (string.IsNullOrEmpty(browser) || !File.Exists(browser))
            Skip ??= "Set FLOWDESK_BROWSER_PATH to a Chromium to read a web page's fields through AT-SPI.";
    }
}

/// <summary>A web page's form, read and filled through the browser's accessibility tree on Linux.</summary>
[Collection("X11 desktop")]
[SupportedOSPlatform("linux")]
public class LinuxWebFormTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private static string Page(string name, [CallerFilePath] string here = "") =>
        new Uri(Path.Combine(Path.GetDirectoryName(here)!, "RealTasks", name)).AbsoluteUri;

    /// <summary>Opens the test form in a Chromium window, started the way FlowDesk starts one, and waits for its fields.</summary>
    private static Process OpenForm(LinuxUiAutomation ui, out string profile, out UiSnapshot form)
    {
        profile = Path.Combine(Path.GetTempPath(), $"flowdesk-webform-{Guid.NewGuid():N}");
        var browser = Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH")!;
        Assert.True(ChromiumPrograms.Is(browser), "The browser is not recognised as Chromium-based.");
        var process = LinuxDesktopTests.Start(browser,
            "--no-sandbox", "--no-first-run", "--disable-gpu", "--force-device-scale-factor=1", "--password-store=basic",
            "--disable-features=Translate", "--disable-background-networking", "--disable-component-update",
            ChromiumPrograms.AccessibilityFlag, $"--user-data-dir={profile}", "--window-position=0,0", "--window-size=1200,760",
            Page("web-form.html"));
        form = LinuxDesktopTests.WaitFor(() => ui.Snapshot(Timeout), s => s?.Controls.Count(c => c.Type == "Edit" && c.Name == "Notes") == 1, seconds: 40)!;
        Assert.NotNull(form);
        Thread.Sleep(300);
        return process;
    }

    private static void Close(Process browser, string profile)
    {
        try { browser.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        browser.Dispose();
        try { Directory.Delete(profile, recursive: true); } catch (IOException) { }
    }

    private static UiControl Field(UiSnapshot form, string name) => form.Controls.Single(c => c.Name == name && c.Type != "Button");

    [LinuxBrowserAccessibilityFact]
    public void Lists_the_page_fields_named_by_the_text_beside_them()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var ui = new LinuxUiAutomation(reader);
        var browser = OpenForm(ui, out var profile, out var form);
        try
        {
            foreach (var c in form.Controls) output.WriteLine(c.ToString());
            // Two columns of label + field: each field is named by the label on its own left, not the one across.
            foreach (var name in new[] { "First Name", "Last Name", "Company", "E-mail", "City", "Notes" })
                Assert.Equal("Edit", Field(form, name).Type);
            Assert.Equal("ComboBox", Field(form, "Country").Type);
            Assert.Equal("CheckBox", Field(form, "Subscribe").Type);
            Assert.False(Field(form, "Subscribe").Checked);
            Assert.True(Field(form, "First Name").Bounds.Left < Field(form, "Last Name").Bounds.Left);
            Assert.Equal(Field(form, "First Name").Bounds.Top, Field(form, "Last Name").Bounds.Top);
            Assert.Contains(form.Controls, c => c is { Type: "Button", Name: "Send" });
            Assert.True(string.IsNullOrEmpty(Field(form, "Country").Value), $"Country reads \"{Field(form, "Country").Value}\"");
        }
        finally
        {
            Close(browser, profile);
        }
    }

    [LinuxBrowserAccessibilityFact]
    public async Task Fills_a_web_form_by_numbers_and_tells_a_click_on_a_label_from_one_in_a_field()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var ui = new LinuxUiAutomation(reader);
        var browser = OpenForm(ui, out var profile, out var form);
        try
        {
            int Id(string name) => Field(form, name).Id;
            var label = Field(form, "First Name").Bounds; // the label "First Name" is left of its field
            var model = new ScriptedChatClient(
                ScriptedChatClient.Call("type_text", new() { ["text"] = "Jan", ["x"] = label.Left - 50, ["y"] = label.Center.Y }),
                ScriptedChatClient.Call("fill_form", new()
                {
                    ["fields"] = new Dictionary<string, object?>[]
                    {
                        new Dictionary<string, object?> { ["control"] = Id("First Name"), ["value"] = "Jan" },
                        new Dictionary<string, object?> { ["control"] = Id("Last Name"), ["value"] = "Example" },
                        new Dictionary<string, object?> { ["control"] = Id("Company"), ["value"] = "Test Co" },
                        new Dictionary<string, object?> { ["control"] = Id("E-mail"), ["value"] = "jan@example.com" },
                        new Dictionary<string, object?> { ["control"] = Id("City"), ["value"] = 12345 },
                        new Dictionary<string, object?> { ["control"] = Id("Country"), ["option"] = "India" },
                        new Dictionary<string, object?> { ["control"] = Id("Subscribe"), ["checked"] = "yes" },
                        new Dictionary<string, object?> { ["control"] = Id("Notes") },
                    },
                }),
                ScriptedChatClient.Call("press_control", new() { ["control"] = form.Controls.Single(c => c is { Type: "Button", Name: "Send" }).Id }),
                ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
            var options = new ComputerUseOptions
            {
                Platform = DesktopPlatform.Linux, SettleDelay = TimeSpan.FromMilliseconds(400),
                TypingDelay = TimeSpan.FromMilliseconds(5), FocusReadTimeout = Timeout,
            };
            var agent = new ComputerUseAgent(new LinuxComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), options,
                uiAutomation: ui, focusReader: reader);
            var result = await agent.RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "linux-webform", Instructions = "Fill the contact form with test data and send it.",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            });

            output.WriteLine($"{result.Outcome}: {result.Summary}");
            var answers = model.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>())
                .DistinctBy(c => c.CallId).Select(c => c.Result?.ToString() ?? "").ToList();
            foreach (var a in answers) output.WriteLine(a);
            Assert.Contains("did not put the cursor in a text field", answers[0]);
            Assert.StartsWith("Filled 7 of 7 fields", answers[1]);
            Assert.Contains("1. [" + Id("First Name") + "] Edit \"First Name\" = \"Jan\". It reads back \"Jan\".", answers[1]);
            Assert.Contains("5. [" + Id("City") + "] Edit \"City\" = \"12345\".", answers[1]); // a number for a text field is taken as text
            Assert.Contains("6. Chose \"India\" in [" + Id("Country") + "]", answers[1]);
            Assert.Contains("7. Checked [" + Id("Subscribe") + "]", answers[1]);
            Assert.Contains("8. Skipped [" + Id("Notes") + "]: the call gave it no value.", answers[1]);
            Assert.StartsWith("Pressed", answers[2]);

            var sent = LinuxDesktopTests.WaitFor(() => ui.Snapshot(Timeout)?.WindowTitle ?? "", t => t.Contains("Sent:"), seconds: 10);
            Assert.Contains("Sent: Jan|Example|Test Co|jan@example.com|12345|India|true|", sent);
        }
        finally
        {
            Close(browser, profile);
        }
    }

    /// <summary>
    /// Fields under a bar that stays on top of the page, under a notice, and mostly below the window's edge are filled
    /// without a click: a click at their centre would follow the bar's link, hit the notice, or be refused.
    /// </summary>
    [LinuxBrowserAccessibilityFact]
    public async Task Fills_fields_that_something_covers_or_the_window_edge_cuts_without_clicking_them()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var ui = new LinuxUiAutomation(reader);
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-covered-{Guid.NewGuid():N}");
        var browser = LinuxDesktopTests.Start(Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH")!,
            "--no-sandbox", "--no-first-run", "--disable-gpu", "--force-device-scale-factor=1", "--password-store=basic",
            "--disable-features=Translate", "--disable-background-networking", "--disable-component-update",
            ChromiumPrograms.AccessibilityFlag, $"--user-data-dir={profile}", "--window-position=0,0", "--window-size=1200,760",
            Page("covered-form.html"));
        try
        {
            static bool AllFields(UiSnapshot? s) =>
                s?.Controls.Count(c => c.Type == "Edit" && c.Name is "Full name" or "Pass code" or "Town" or "Last field") == 4;
            var form = LinuxDesktopTests.WaitFor(() => ui.Snapshot(Timeout), AllFields, seconds: 40)!;
            Assert.NotNull(form);
            Thread.Sleep(500);
            // The page has scrolled by now; take a fresh list that still holds every field.
            form = LinuxDesktopTests.WaitFor(() => ui.Snapshot(Timeout), AllFields, seconds: 20)!;
            Assert.NotNull(form);
            int Id(string name) => Field(form, name).Id;
            foreach (var c in form.Controls) output.WriteLine($"[{c.Id}] {c.Type} \"{c.Name}\" at {c.Bounds}");

            var model = new ScriptedChatClient(
                ScriptedChatClient.Call("fill_form", new()
                {
                    ["fields"] = new Dictionary<string, object?>[]
                    {
                        new Dictionary<string, object?> { ["control"] = Id("Full name"), ["value"] = "Ada Example" },
                        new Dictionary<string, object?> { ["control"] = Id("Pass code"), ["value"] = "test-code-1" },
                        new Dictionary<string, object?> { ["control"] = Id("Town"), ["value"] = "Springfield" },
                        new Dictionary<string, object?> { ["control"] = Id("Last field"), ["value"] = "Done" },
                    },
                }),
                ScriptedChatClient.Call("task_failed", new() { ["reason"] = "stop" }));
            var options = new ComputerUseOptions
            {
                Platform = DesktopPlatform.Linux, SettleDelay = TimeSpan.FromMilliseconds(400),
                TypingDelay = TimeSpan.FromMilliseconds(5), FocusReadTimeout = Timeout,
            };
            var agent = new ComputerUseAgent(new LinuxComputer(), new FakeAgentFactory(model), new NoAppsLauncher(), options,
                uiAutomation: ui, focusReader: reader);
            await agent.RunAsync(new ComputerUseTaskRequest
            {
                TaskId = "linux-covered", Instructions = "Fill the form with test data.",
                Llm = new LlmSettings { Provider = LlmProviders.OpenAICompatible, Model = "test-model", ApiKey = "" },
            });

            var answers = model.Requests.SelectMany(r => r).SelectMany(m => m.Contents.OfType<Microsoft.Extensions.AI.FunctionResultContent>())
                .DistinctBy(c => c.CallId).Select(c => c.Result?.ToString() ?? "").ToList();
            foreach (var a in answers) output.WriteLine(a);
            Assert.StartsWith("Filled 4 of 4 fields", answers[0]);
            Assert.Contains("It reads back \"Ada Example\"", answers[0]);
            Assert.Contains("It reads back \"Done\"", answers[0]);
            // Nothing followed the bar's links, and every field holds what was typed (the pass code by its length).
            var title = LinuxDesktopTests.WaitFor(() => ui.Snapshot(Timeout)?.WindowTitle ?? "", t => t.Contains("Done") || t.Contains("Left"), seconds: 10);
            Assert.Contains("Form: Ada Example|11|Springfield|Done", title);
        }
        finally
        {
            Close(browser, profile);
        }
    }

    /// <summary>
    /// Light labels on small dark buttons in a notice card, rendered by a real browser: the text engine alone tends to
    /// skip them; FlowDesk's second look finds them where the buttons are.
    /// </summary>
    [LinuxBrowserAccessibilityFact]
    public async Task Light_labels_on_small_dark_buttons_in_a_browser_are_found_where_the_buttons_are()
    {
        if (new TesseractEngine().Problem is not null) return;
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var ui = new LinuxUiAutomation(reader);
        var profile = Path.Combine(Path.GetTempPath(), $"flowdesk-notice-{Guid.NewGuid():N}");
        var browser = LinuxDesktopTests.Start(Environment.GetEnvironmentVariable("FLOWDESK_BROWSER_PATH")!,
            "--no-sandbox", "--no-first-run", "--disable-gpu", "--force-device-scale-factor=1", "--password-store=basic",
            "--disable-features=Translate", "--disable-background-networking", "--disable-component-update",
            ChromiumPrograms.AccessibilityFlag, $"--user-data-dir={profile}", "--window-position=0,0", "--window-size=1200,760",
            Page("notice-card.html"));
        try
        {
            var page = LinuxDesktopTests.WaitFor(() => ui.Snapshot(Timeout),
                s => s?.Controls.Count(c => c.Type == "Button" && c.Name is "Got it" or "Options") == 2, seconds: 40)!;
            Assert.NotNull(page);
            Thread.Sleep(500);
            page = ui.Snapshot(Timeout)!;
            var gotIt = page.Controls.Single(c => c is { Type: "Button", Name: "Got it" }).Bounds;
            var options = page.Controls.Single(c => c is { Type: "Button", Name: "Options" }).Bounds;
            var shot = new LinuxComputer().CaptureScreen();
            var text = new ScreenTextReader(new TesseractEngine());

            var plain = await text.ReadAsync(shot, null, CancellationToken.None);
            output.WriteLine($"Without the second look: \"Got it\" {(ScreenTextReader.Holds(plain, "Got it") ? "found" : "missed")}, " +
                             $"\"Options\" {(ScreenTextReader.Holds(plain, "Options") ? "found" : "missed")}");
            foreach (var (find, button) in new[] { ("Got it", gotIt), ("Options", options) })
            {
                var lines = await text.ReadLookingForAsync(shot, null, find, CancellationToken.None);
                var line = Assert.Single(lines, l => l.Text.Contains(find, StringComparison.Ordinal));
                output.WriteLine($"{find}: read at {line.Bounds}, the button is at {button}");
                var centre = line.Bounds.Center;
                Assert.InRange(centre.X, button.Left, button.Left + button.Width);
                Assert.InRange(centre.Y, button.Top, button.Top + button.Height);
            }
        }
        finally
        {
            Close(browser, profile);
        }
    }

    /// <summary>Sending a form changes a small part of the screen: that part is read again, and the text agrees with a full read.</summary>
    [LinuxBrowserAccessibilityFact]
    public void After_a_small_change_only_the_changed_part_is_read_again_and_the_text_agrees_with_a_full_read()
    {
        if (new TesseractEngine().Problem is not null) return;
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var ui = new LinuxUiAutomation(reader);
        var browser = OpenForm(ui, out var profile, out var form);
        try
        {
            var computer = new LinuxComputer();
            var size = computer.GetScreenSize();
            ComputerTools Tools() => new(computer, new ScreenScaler(size, size.Width, size.Height), new NoAppsLauncher(), new ComputerUseOptions(), (_, _) => { })
            {
                Text = new ScreenTextReader(new TesseractEngine()),
            };
            var tools = Tools();
            var wait = TimeSpan.FromSeconds(30);
            Assert.NotNull(tools.TextTargets(computer.CaptureScreen(), wait, CancellationToken.None));

            computer.Click(Field(form, "First Name").Bounds.Center, MouseButton.Left, 1);
            computer.TypeText("Jansen", TimeSpan.FromMilliseconds(5));
            // Sending names the tab after what was sent: text outside a field, which every OCR engine reads.
            computer.Click(form.Controls.Single(c => c is { Type: "Button", Name: "Send" }).Bounds.Center, MouseButton.Left, 1);
            Thread.Sleep(800);
            var shot = computer.CaptureScreen();
            var timer = Stopwatch.StartNew();
            var partly = tools.TextTargets(shot, wait, CancellationToken.None)!;
            var partTime = timer.Elapsed;
            timer.Restart();
            var whole = Tools().TextTargets(shot, wait, CancellationToken.None)!;
            output.WriteLine($"Read again in part in {partTime.TotalMilliseconds:0} ms, whole in {timer.Elapsed.TotalMilliseconds:0} ms");
            output.WriteLine(partly);
            output.WriteLine("---- whole");
            output.WriteLine(whole);

            Assert.Contains("Sent:", partly); // OCR can misread the name itself; the title changing is what counts
            static HashSet<string> Words(string text) => text.Split([' ', '\n', '"'], StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Any(char.IsLetter)).ToHashSet();
            var (a, b) = (Words(partly), Words(whole));
            var agree = a.Intersect(b).Count() / (double)a.Union(b).Count();
            Assert.True(agree >= 0.85, $"The words agree {agree:P0}.\nIn part: {partly}\nWhole: {whole}");
            Assert.True(partTime < timer.Elapsed, "Reading the changed part was not quicker than reading the whole screen.");
        }
        finally
        {
            Close(browser, profile);
        }
    }

    /// <summary>"On web pages: Pixels" asks the window in front whether it shows a page: a browser's page does, an editor does not.</summary>
    [LinuxBrowserAccessibilityFact]
    public void A_browser_showing_a_page_counts_as_a_web_page_and_an_editor_does_not()
    {
        var reader = LinuxFocusReader.Create();
        reader.Read(Timeout);
        var ui = new LinuxUiAutomation(reader);
        var browser = OpenForm(ui, out var profile, out _);
        try
        {
            var timer = Stopwatch.StartNew();
            Assert.True(LinuxDesktopTests.WaitFor(() => ui.ShowsWebPage(Timeout), seen => seen == true, seconds: 10) == true);
            output.WriteLine($"Seen as a web page in {timer.ElapsedMilliseconds} ms");

            using (var editor = LinuxDesktopTests.Start("mousepad", "--disable-server"))
            {
                try
                {
                    Assert.True(LinuxDesktopTests.WaitFor(() => ui.ShowsWebPage(Timeout), seen => seen == false, seconds: 20) == false,
                        "The editor in front was taken for a web page.");
                }
                finally
                {
                    editor.Kill(entireProcessTree: true);
                }
            }
            Assert.True(LinuxDesktopTests.WaitFor(() => ui.ShowsWebPage(Timeout), seen => seen == true, seconds: 10) == true,
                "The browser was not taken for a web page again once the editor closed.");
        }
        finally
        {
            Close(browser, profile);
        }
    }
}
