using System.Text.Json;
using Autodesk.Revit.UI;
using RevitMCP;
using RevitMCP.Addin;
using RevitMCP.Setup;

// Exercise the real runner and compiler against a synthetic document. The
// preview and commit deliberately get different IDs for the same new level.
var tool = ScriptCatalog.Tools.Single();
var app = new UIApplication();
var ui = app.ActiveUIDocument;
var doc = ui.Document;
var clock = new TestClock();
var runner = new ScriptRunner(clock);
const string code = "var level = Level.Create(doc, 37.5); return new { id = level.Id.Value, height = level.Elevation };";
int passed = 0;

JsonElement Call(object args, string session = "A", CancellationToken stop = default)
{
    var input = JsonSerializer.SerializeToElement(args);
    tool.Validate(input);
    var output = runner.Run(app, tool.Name, input, session, () => app.Application.Revision, stop);
    return JsonSerializer.SerializeToElement(output);
}
void Check(bool ok, string test)
{
    if (!ok || app.Application.InGroup || app.Application.IsModifiable) throw new Exception($"FAIL {test}");
    Console.WriteLine($"PASS {++passed}  {test}");
}
void Reject(Action run, string message, string test)
{
    int before = app.Application.Items.Count;
    try { run(); }
    catch (Exception e) when (e.Message.Contains(message, StringComparison.OrdinalIgnoreCase))
    {
        Check(before == app.Application.Items.Count, test);
        return;
    }
    throw new Exception($"Expected rejection for {test}.");
}
string Token(JsonElement answer) => answer.GetProperty("preview_token").GetString()!;
string Preview() => Token(Call(new { code, capture = "both" }));
JsonElement Commit(string token, string session = "A") => Call(new { mode = "commit", preview_token = token }, session);

var preview = Call(new { code, capture = "both" });
Check(doc.Items.Count == 0 && preview.GetProperty("transaction").GetString() == "RolledBack"
    && preview.GetProperty("created_ids")[0].GetInt64() == 100 && ScriptReview.Calls == 1
    && preview.GetProperty("captures")[0].GetProperty("during").GetInt32() == 1, "capture before rollback");
var kept = Commit(Token(preview));
Check(doc.Items.Count == 1 && kept.GetProperty("result").GetProperty("id").GetInt64() == 101
    && kept.GetProperty("transaction").GetString() == "Committed" && ScriptReview.Calls == 2
    && kept.GetProperty("captures")[0].GetProperty("mode").GetString() == "both", "separate review and commit");
Reject(() => Commit(Token(preview)), "stale", "single use");
string token = Preview();
Reject(() => Commit(token, "B"), "stale", "different connection");
Reject(() => Call(new { mode = "commit", preview_token = token, code = code + " " }), "mismatched", "changed code");
token = Preview();
doc.Revision++;
Reject(() => Commit(token), "stale", "changed revision");
token = Preview();
ui.ActiveView.Id = new(55);
Reject(() => Commit(token), "stale", "changed view");
token = Preview();
ui.Selected++;
Reject(() => Commit(token), "stale", "changed selection");
token = Preview();
ui.Document = new();
Reject(() => Commit(token), "stale", "changed document");
ui.Document = doc;
token = Preview();
clock.Minutes += 10;
Reject(() => Commit(token), "stale", "expired preview");

token = Preview();
doc.ModifiedId++;
Reject(() => Commit(token), "number of additions", "different modified IDs");
token = Preview();
doc.DeletedId++;
Reject(() => Commit(token), "number of additions", "different deleted IDs");
token = Token(Call(new { code = "if (doc.NextId > 500) Level.Create(doc, 5);" + code }));
doc.NextId = 501;
Reject(() => Commit(token), "number of additions", "different addition count");
ScriptReview.Decision = "cancel";
Reject(() => Preview(), "cancelled", "review denied");
ScriptReview.Decision = "once";
Reject(() => Call(new { code = code + "\u200B" }), "control", "hidden formatting");
Reject(() => Call(new { code, trust = true }), "unknown", "client cannot grant trust");
Reject(() => Call(new { code = "return missing_identifier;" }), "request.cs(1,8)", "source diagnostics");
Reject(() => Call(new { code = "Level.Create(doc,5); throw new Exception(\"abort\");" }), "abort", "script error");
Reject(() => Call(new { code = "Level.Create(doc,5); return new string('a', 65536);" }), "64 KiB", "large result");
Reject(() => Call(new { code = "Level.Create(doc,5); return double.NaN;" }), "64 KiB", "invalid result");
doc.RejectEdit = true;
Reject(() => Preview(), "test failure", "Revit failure");
doc.RejectEdit = false;
doc.RejectRollback = true;
Reject(() => Preview(), "Expected RolledBack", "rollback status");
doc.RejectRollback = false;
token = Preview();
doc.RejectCommit = true;
Reject(() => Commit(token), "Expected Committed", "group status");
doc.RejectCommit = false;
token = Preview();
ModelTools.Fail = true;
Reject(() => Commit(token), "capture failure", "capture failure rolls back commit");
ModelTools.Fail = false;
token = Preview();
using var stop = new CancellationTokenSource();
ModelTools.Stop = stop;
Reject(() => Call(new { mode = "commit", preview_token = token }, "A", stop.Token), "cancel", "cancel during capture");
ModelTools.Stop = null;

ScriptReview.Decision = "trust";
token = Preview();
ScriptReview.Decision = "cancel";
int shown = ScriptReview.Calls;
Commit(token);
Check(runner.HasTrust && doc.Items.Count == 2 && shown == ScriptReview.Calls, "local trust skips the next review");
Reject(() => Call(new { code }, "B"), "cancel", "trust bound to connection");
ui.Document = new();
Reject(() => Preview(), "cancel", "trust bound to document");
ui.Document = doc;
clock.Minutes += 30;
Reject(() => Preview(), "cancel", "trust expiry");
ScriptReview.Decision = "trust";
token = Preview();
runner.Revoke();
Reject(() => Commit(token), "stale", "ribbon revocation clears previews");
Check(!runner.HasTrust, "ribbon revocation clears trust");
token = Preview();
runner.Disconnect("A");
Reject(() => Commit(token), "stale", "disconnect clears previews");
Check(!runner.HasTrust, "disconnect clears trust");

var plan = JsonSerializer.Deserialize<JsonElement>("""
    {"units":"ft","level_id":1,"walls":[
        {"id":"A","type_id":2,"start":[0,0],"end":[10,0],"thickness":0.5,"height":8}]}
    """);
JsonElement House(object args) => JsonSerializer.SerializeToElement(
    runner.Run(app, "build_house", JsonSerializer.SerializeToElement(args), "A", () => doc.Revision, default));
JsonElement Build(string token) => House(new { mode = "commit", preview_token = token });
Reject(() => House(new { plan, code }), "supply plan", "house cannot run a script");
Reject(() => House(new { plan }), "delete existing", "house cannot delete existing elements");
doc.DeletedId = 0;
doc.MissingEvent = true;
Reject(() => House(new { plan }), "did not report", "no house token without a change event");
doc.MissingEvent = false;
HouseBuilder.SecondStep = true;
var twoSteps = House(new { plan });
Check(twoSteps.GetProperty("created_count").GetInt32() == 2 && doc.Items.Count == 2,
    "preview tracks and rolls back both house and stair transactions");
HouseBuilder.SecondStep = false;
ScriptReview.Decision = "once";
Reject(() => Build(Token(twoSteps)), "number of additions", "a missing second step invalidates a reviewed build");
Check(doc.Items.Count == 2, "a changed stair transaction rolls back the full group");
ScriptReview.Decision = "trust";
shown = ScriptReview.Calls;
var house = House(new { plan });
Check(ScriptReview.Calls == shown && doc.Items.Count == 2 && house.GetProperty("result").GetProperty("height").GetDouble() == 8
    && house.GetProperty("captures")[0].GetProperty("mode").GetString() == "both", "typed preview measures then rolls back");
Check(!runner.HasTrust, "typed preview cannot grant script trust");
Reject(() => Commit(Token(house)), "stale", "house token cannot commit code");
var unverifiedFamily = new
{
    units = "ft", level_id = 1, walls = plan.GetProperty("walls"),
    fixtures = new[] { new { id = "WC", kind = "toilet", type_id = 12, point = new[] { 3, 2 }, angle = 270, elevation = 0 } }
};
token = Token(House(new { plan = unverifiedFamily }));
Reject(() => Build(token), "front_offset_degrees", "uncalibrated family can preview only");
Check(ScriptReview.Calls == shown && doc.Items.Count == 2, "unverified front cannot reach approval or change the model");
token = Preview();
Reject(() => Build(token), "stale", "code token cannot commit a house");
ScriptReview.Decision = "cancel";
token = Token(House(new { plan }));
Reject(() => Build(token), "cancel", "trusted code cannot authorize a house");
Check(runner.HasTrust && ScriptReview.LastPlan == PlanReader.Read(plan).ToReviewText(), "house approval shows exact plan");
runner.Revoke();
ScriptReview.Decision = "once";
token = Token(House(new { plan }));
Reject(() => House(new { mode = "commit", preview_token = token, plan }), "supply plan", "commit cannot replace plan");
token = Token(House(new { plan }));
HouseBuilder.Fail = true;
Reject(() => Build(token), "measurement failed", "post-commit measurement failure rolls back group");
HouseBuilder.Fail = false;
token = Token(House(new { plan }));
Check(Build(token).GetProperty("approval").GetString() == "once" && doc.Items.Count == 3, "reviewed house commit");
Reject(() => Build(token), "stale", "house token spent");
ScriptReview.Decision = "cancel";
Reject(() => Preview(), "cancel", "house approval cannot authorize code");
JsonElement Auto(string target, string handle) =>
    House(new { mode = "commit", preview_token = handle, auto_document_id = target });
Reject(() => House(new { plan, auto_document_id = "123-456" }), "typed house commit", "no automatic preview privilege");
token = Token(House(new { plan }));
Reject(() => Auto("123-999", token), "different document", "automatic target is pinned");
Reject(() => Auto("123-456", token), "stale", "wrong target consumes the handle");
HouseSample.Occupied = true;
token = Token(House(new { plan }));
Reject(() => Auto("123-456", token), "empty project", "occupied automatic target refused");
HouseSample.Occupied = false;
token = Token(House(new { plan = unverifiedFamily }));
Reject(() => Auto("123-456", token), "front_offset_degrees", "automatic builds still require family calibration");
token = Token(House(new { plan }));
shown = ScriptReview.Calls;
var unattended = Auto("123-456", token);
Check(unattended.GetProperty("approval").ValueEquals("automatic_house") &&
    unattended.GetProperty("transaction").ValueEquals("Committed") && ScriptReview.Calls == shown &&
    !runner.HasTrust, "automatic house commits only the previewed plan without enabling scripts");
Reject(() => Auto("123-456", token), "stale", "single-use automatic token");
Reject(() => Preview(), "cancel", "automatic house grants no C# trust");

// Exercise the actual Setup probe against the runner with no real document.
if (args is [var references])
{
    var compiler = new ScriptCompiler(Path.Combine(references, "RevitAPI.dll"), Path.Combine(references, "RevitAPIUI.dll"));
    Check(compiler.Compile(ConnectionCheck.Sample, default).Length > 0,
        $"setup sample compiles against the supplied Revit API references for {Target.Year}");
}
var testApp = new UIApplication();
var testRunner = new ScriptRunner();
string scenario = "";
int scripts = 0, reads = 0;
Task<JsonElement> Probe(string name, object input)
{
    if (name == "get_revit_project_info")
        return Task.FromResult(JsonSerializer.SerializeToElement(new
        {
            document_id = scenario == "switch" && reads > 1 ? "other" : "project",
            document_title = "Test", revit_version = Target.Year.ToString(),
            file_path = scenario == "saved" ? "file.rvt" : "",
            is_family_document = scenario == "family", is_read_only = scenario == "locked"
        }));
    if (name == "list_levels")
    {
        double height = scenario == "existing" ? 18 : 0;
        var levels = new List<object> { new { id = 1, name = "L1", elevation_ft = height, project_elevation_ft = height } };
        if (++reads == 2 && scenario == "extra")
            levels.Add(new { id = 2, name = "Residual", elevation_ft = 18, project_elevation_ft = 18 });
        return Task.FromResult(JsonSerializer.SerializeToElement(new { levels }));
    }
    var data = JsonSerializer.SerializeToElement(input);
    if (name != "execute_revit_code" || data.GetProperty("mode").GetString() != "preview" ||
        data.GetProperty("code").GetString() != ConnectionCheck.Sample || ++scripts > 1)
        throw new Exception("Unexpected script, commit or retry.");
    tool.Validate(data);
    var reply = testRunner.Run(testApp, name, data, "diagnostic", () => testApp.Application.Revision, default);
    return Task.FromResult(JsonSerializer.SerializeToElement(reply));
}
Check((await ConnectionCheck.VerifyAsync(Probe, false)).Contains("Connected") && scripts == 0 && reads == 0,
    "setup connection check never requests a script");
foreach (var test in new[] { "saved", "family", "locked", "existing", "cancel", "extra", "switch", "ok" })
{
    scenario = test;
    scripts = reads = 0;
    ScriptReview.Decision = test == "cancel" ? "cancel" : "once";
    string? answer = null;
    try { answer = await ConnectionCheck.VerifyAsync(Probe, true); }
    catch (OperationCanceledException) when (test == "cancel") { }
    catch (InvalidOperationException ex) when (test != "ok" &&
        ex.Message.Contains(test switch { "extra" or "switch" => "rollback", "cancel" => "cancel", _ => "No script ran" })) { }
    Check((test == "ok" ? answer?.Contains("rolled back") == true : answer == null) &&
        scripts == (test is "saved" or "family" or "locked" or "existing" ? 0 : 1) &&
        testApp.Application.Items.Count == 0 && !testRunner.HasTrust, $"setup preview: {test}");
}

var drawing = new Autodesk.Revit.DB.View { Id = new(32) };
var browser = new Autodesk.Revit.DB.View { Id = new(3651), ViewType = Autodesk.Revit.DB.ViewType.ProjectBrowser };
ui.ActiveGraphicalView = drawing;
ui.ActiveView = browser;
ScriptReview.Decision = "once";
var viewProbe = Call(new { code = "return view.Id.Value;" });
Check(viewProbe.GetProperty("result").GetInt64() == 32, "script sees floor plan with browser focus");
ui.ActiveView = drawing;
Check(Commit(Token(viewProbe)).GetProperty("result").GetInt64() == 32, "same plan remains valid after focus returns");
ui.ActiveView = browser;
browser.ViewType = Autodesk.Revit.DB.ViewType.SystemBrowser;
Check(WorkingView.Require(ui) == drawing, "system browser also preserves the graphical view");
token = Preview();
ui.ActiveGraphicalView = new Autodesk.Revit.DB.View { Id = new(33) };
Reject(() => Commit(token), "stale", "browser focus cannot hide a changed drawing");
ui.ActiveGraphicalView = null;
Reject(() => Preview(), "drawing view", "no active drawing refuses an edit before review");
ui.ActiveView = new Autodesk.Revit.DB.View { ViewType = Autodesk.Revit.DB.ViewType.Schedule };
ui.ActiveGraphicalView = drawing;
Check(WorkingView.Require(ui) == ui.ActiveView, "a schedule remains the active view");

internal sealed class TestClock : TimeProvider
{
    public long Minutes;
    public override long GetTimestamp() => Minutes * 60 * TimestampFrequency;
}
