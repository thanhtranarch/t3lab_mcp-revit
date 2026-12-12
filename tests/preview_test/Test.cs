// Review before apply and wire protocol 1 without the host: canonical argument hash, model change counter, preview tokens
// (single use, expiry, bound to tool / arguments / model / model state, capacity), the delete guard's consent rules, the
// read-back after a write (WriteCheck.cs), the auth token (Auth.cs) and the static check of Python code (ScriptCheck.cs).
// dotnet run --project tests/preview_test   (exit code = number of failures)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using T3LabRevit.Core;

static class Test
{
    static int _fail;
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) _fail++; }

    static Dictionary<string, object> D(params object[] kv)
    {
        var d = new Dictionary<string, object>();
        for (int i = 0; i < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
        return d;
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>One listener that answers a health line with this text; true when Auth sees an instance of ours there.</summary>
    static bool FakeInstance(string reply)
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        var server = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                using (var c = l.AcceptTcpClient())
                using (var reader = new StreamReader(c.GetStream()))
                using (var writer = new StreamWriter(c.GetStream()) { AutoFlush = true })
                {
                    reader.ReadLine();
                    writer.Write(reply + "\n");
                }
            }
            catch (Exception) { }
        });
        bool found = Auth.OtherInstanceAnswers(port, port, 2000);
        l.Stop();
        server.Wait(2000);
        return found;
    }

    /// <summary>The findings of the script check as "code@line" joined by commas, for short checks.</summary>
    static string Codes(string code) => string.Join(",", ScriptCheck.Find(code, null).Select(f => f.Code + "@" + f.Line));

    static int Main()
    {
        // 1 argument hash: key order, key case, nulls, the preview switches and the pin do not matter; values do
        string h = ArgsHash.Of(D("element_ids", new object[] { 1001, 1002 }, "values", D("Comments", "Checked", "Mark", "A")));
        Check(Regex.IsMatch(h, "^[0-9a-f]{64}$"), "hash is 64 hex");
        Check(h == ArgsHash.Of(D("VALUES", D("mark", "A", "comments", "Checked"), "Element_Ids", new List<object> { 1001L, 1002L })),
            "same hash: other key order and case, list type, int vs long");
        Check(h == ArgsHash.Of(D("element_ids", new object[] { 1001, 1002 }, "values", D("Comments", "Checked", "Mark", "A"),
            "dry_run", true, "preview_token", "pv1:x", "revit_document", "B.rvt", "target", null)), "same hash: dry_run, preview_token, revit_document and nulls left out");
        Check(h != ArgsHash.Of(D("element_ids", new object[] { 1002, 1001 }, "values", D("Comments", "Checked", "Mark", "A"))), "list order matters");
        Check(h != ArgsHash.Of(D("element_ids", new object[] { 1001, 1002 }, "values", D("Comments", "Checked", "Mark", "B"))), "a value matters");
        Check(ArgsHash.Of(D("x", 1)) == ArgsHash.Of(D("x", 1.0m)) && ArgsHash.Of(D("x", 1.5)) == ArgsHash.Of(D("x", 1.50m)), "1 = 1.0, 1.5 = 1.50");
        Check(ArgsHash.Of(D("x", 1)) != ArgsHash.Of(D("x", "1")), "number 1 differs from text 1");
        Check(ArgsHash.Of(D("x", true)) != ArgsHash.Of(D("x", "true")), "true differs from text true");
        Check(ArgsHash.Canonical(D("b", 2, "a", "q\"\\\n")) == "{\"a\":\"q\\\"\\\\\\u000a\",\"b\":2}", "canonical text: sorted, escaped");
        // the same vector as tests/smoke_bridge.py checks against tests/mock_revit.py canonical(): one hash in both languages
        Check(ArgsHash.Of(D("element_ids", new object[] { 1001, 1002 }, "values", D("Comments", "Checked", "Mark", "A"), "dry_run", true))
            == "8d010fd71c02f51297eaaae603596d356888053d4392326e37ed852c862a16d6", "shared test vector (C# = Python mock)");

        // 2 model state
        var docs = new DocStates();
        string s0 = docs.Current("C:\\m.rvt");
        Check(s0 == docs.Current("c:\\M.RVT"), "state stable, key case-insensitive");
        docs.Changed("C:\\m.rvt");
        Check(s0 != docs.Current("C:\\m.rvt"), "a change moves the state");
        string s1 = docs.Current("C:\\m.rvt");
        docs.Changed("C:\\other.rvt");
        Check(s1 == docs.Current("C:\\m.rvt"), "a change elsewhere does not");
        docs.Forget("C:\\m.rvt");
        Check(s1 != docs.Current("C:\\m.rvt") && s0 != docs.Current("C:\\m.rvt"), "closing and reopening starts a new generation");

        // 3 tokens
        DateTime now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var store = new PreviewTokens(TimeSpan.FromMinutes(15), 3, () => now);
        string state = docs.Current("m");
        PreviewTicket t = store.Issue("set_parameter", h, "m", "m.rvt", state, "rows");
        Check(Regex.IsMatch(t.Token, "^pv1:[0-9a-f]{64}$"), "token is pv1: + 64 hex (the Harness checks this shape)");
        Check(t.Token != store.Issue("set_parameter", h, "m", "m.rvt", state, null).Token, "tokens are random, never the same twice");
        Check(store.Redeem(t.Token, "set_parameter", h, "m", state, out PreviewTicket got) == PreviewRefusal.None && (string)got.Payload == "rows",
            "apply with the same tool, arguments, model and state: accepted, payload back");
        Check(store.Redeem(t.Token, "set_parameter", h, "m", state, out _) == PreviewRefusal.Used, "single use: second apply refused (already_used)");
        Check(store.Redeem("pv1:" + new string('0', 64), "set_parameter", h, "m", state, out _) == PreviewRefusal.Unknown, "unknown token refused");
        Check(store.Redeem(null, "set_parameter", h, "m", state, out _) == PreviewRefusal.Unknown, "missing token refused");

        t = store.Issue("set_parameter", h, "m", "m.rvt", state, null);
        Check(store.Redeem(t.Token, "delete_elements", h, "m", state, out _) == PreviewRefusal.ToolMismatch, "other tool refused");
        Check(store.Redeem(t.Token, "set_parameter", h, "m", state, out _) == PreviewRefusal.Used, "a refused token is spent too");
        t = store.Issue("set_parameter", h, "m", "m.rvt", state, null);
        Check(store.Redeem(t.Token, "set_parameter", "0" + h.Substring(1), "m", state, out _) == PreviewRefusal.ArgumentsChanged, "other arguments refused");
        t = store.Issue("set_parameter", h, "m", "m.rvt", state, null);
        Check(store.Redeem(t.Token, "set_parameter", h, "other", state, out _) == PreviewRefusal.DocumentMismatch, "other model refused");
        t = store.Issue("set_parameter", h, "m", "m.rvt", state, null);
        docs.Changed("m");
        Check(store.Redeem(t.Token, "set_parameter", h, "m", docs.Current("m"), out _) == PreviewRefusal.DocumentChanged, "model changed since the preview: refused");

        state = docs.Current("m");
        t = store.Issue("set_parameter", h, "m", "m.rvt", state, null);
        now = now.AddMinutes(15).AddSeconds(1);
        Check(store.Redeem(t.Token, "set_parameter", h, "m", state, out _) == PreviewRefusal.Expired, "after 15 min: expired");
        t = store.Issue("set_parameter", h, "m", "m.rvt", state, null);
        now = now.AddMinutes(16);
        store.Issue("set_parameter", h, "m", "m.rvt", state, null);   // sweeps the expired one
        Check(store.Redeem(t.Token, "set_parameter", h, "m", state, out _) == PreviewRefusal.Expired, "expired and swept: still says expired");

        // capacity: the oldest goes
        var small = new PreviewTokens(TimeSpan.FromMinutes(15), 2, () => now);
        PreviewTicket a = small.Issue("x", h, "m", "m", state, null), b = small.Issue("x", h, "m", "m", state, null), c = small.Issue("x", h, "m", "m", state, null);
        Check(small.Count == 2 && small.Redeem(a.Token, "x", h, "m", state, out _) == PreviewRefusal.Unknown, "full store drops the oldest token");
        Check(small.Redeem(c.Token, "x", h, "m", state, out _) == PreviewRefusal.None, "newest still valid");

        // closing a model drops its tokens
        PreviewTicket k = store.Issue("x", h, "closed", "closed.rvt", docs.Current("closed"), null);
        store.ForgetDocument("closed");
        Check(store.Redeem(k.Token, "x", h, "closed", docs.Current("closed"), out _) == PreviewRefusal.DocumentChanged, "model closed: its tokens are stale");

        Check(PreviewTokens.Reason(PreviewRefusal.DocumentChanged) == "model_changed" && PreviewTokens.Reason(PreviewRefusal.Used) == "already_used", "reason words");

        // 4 delete guard (DeleteConsent.cs): what goes without being asked
        var asked = new HashSet<long> { 2001 };
        var reviewed = new HashSet<long> { 2003 };
        Check(DeleteConsent.Unasked(new long[] { 2001, 2002, 2003, 2002 }, asked, reviewed, false).SequenceEqual(new long[] { 2002 }),
            "hidden delete: not named, not previewed, once");
        Check(DeleteConsent.Unasked(new long[] { 2001, 2002 }, asked, null, true).Count == 0, "allow_delete allows them all");
        Check(DeleteConsent.Unasked(new long[] { 2001 }, asked, null, false).Count == 0, "what the call named is not hidden");
        Check(DeleteConsent.Unasked(new long[] { 2003 }, new HashSet<long>(), reviewed, false).Count == 0, "what its preview showed is not hidden");
        Check(DeleteConsent.Unasked(new long[] { 5, 4 }, null, null, false).SequenceEqual(new long[] { 4, 5 }), "no names, no preview: all hidden, sorted");
        var items = new List<DeleteConsent.Item>
        {
            new DeleteConsent.Item { Id = 1, UniqueId = "u-1", Category = "Doors", Name = "D1" },
            new DeleteConsent.Item { Id = 2, Category = "Doors", Name = "D2" },
            new DeleteConsent.Item { Id = 3, Category = "Windows", Name = "W1" },
            new DeleteConsent.Item { Id = 4, Category = null, Name = null },
        };
        Dictionary<string, object> details = DeleteConsent.Details(items);
        var cats = (List<object>)details["by_category"];
        Check((int)details["deleted_total"] == 4 && cats.Count == 3 && (string)((Dictionary<string, object>)cats[0])["category"] == "Doors"
            && (int)((Dictionary<string, object>)cats[0])["count"] == 2, "details: total, categories most first");
        Check(((List<object>)details["deleted"]).Count == 4, "details: the elements");
        Check((string)((Dictionary<string, object>)((List<object>)details["deleted"])[0])["uniqueId"] == "u-1", "details: each element keeps its uniqueId");
        Check(DeleteConsent.Summary(items) == "4 elements (2 Doors, 1 (no category), 1 Windows)", "summary line: " + DeleteConsent.Summary(items));
        var many = new List<DeleteConsent.Item>();
        for (int i = 0; i < 250; i++) many.Add(new DeleteConsent.Item { Id = i, Category = "Walls" });
        Check(((List<object>)DeleteConsent.Details(many)["deleted"]).Count == DeleteConsent.MaxListed
            && (int)DeleteConsent.Details(many)["deleted_total"] == 250, "details: at most MaxListed elements, total counts all");
        var ex = new DeleteNeedsConsentException("delete_elements", items.Take(2).ToList());
        Check(ex.Message.Contains("2 elements (2 Doors)") && ex.Message.Contains("nothing was changed"), "refusal message");
        Check(ArgsHash.Of(D("element_ids", new object[] { 1 }, "allow_delete", true)) == ArgsHash.Of(D("element_ids", new object[] { 1 })),
            "allow_delete is not part of the argument hash");

        // 5 after every write (WriteCheck.cs): what was meant to land, read back
        WriteCheck.Value V(object shown, string key) => new WriteCheck.Value { Shown = shown, Key = key };
        var model = new Dictionary<long, IDictionary<string, WriteCheck.Value>>
        {
            [10] = new Dictionary<string, WriteCheck.Value> { ["Mark"] = V("A", "\"A\""), ["Length"] = V(3000.0, "3000") },
            [11] = new Dictionary<string, WriteCheck.Value> { ["Mark"] = V("B", "\"B\"") },
        };
        Func<long, IDictionary<string, WriteCheck.Value>> read = id => model.TryGetValue(id, out IDictionary<string, WriteCheck.Value> v) ? v : null;
        var expected = new List<WriteCheck.Expect>
        {
            new WriteCheck.Expect { Id = 10, UniqueId = "u-10", Field = "Mark", Expected = V("A", "\"A\"") },
            new WriteCheck.Expect { Id = 10, UniqueId = "u-10", Field = "Length", Expected = V(3500.0, "3500") },
            new WriteCheck.Expect { Id = 11, Field = WriteCheck.ExistsField, Expected = V(true, "true") },
            new WriteCheck.Expect { Id = 12, Field = WriteCheck.ExistsField, Expected = V(false, "false") },
            new WriteCheck.Expect { Id = 13, UniqueId = "u-13", Field = WriteCheck.ExistsField, Expected = V(true, "true") },
            new WriteCheck.Expect { Id = 11, Field = WriteCheck.ModifiedField },
        };
        Dictionary<string, object> verify = WriteCheck.Compare(expected, read);
        var mism = (List<object>)verify["mismatched"];
        Check((int)verify["checked"] == 5 && (int)verify["matched"] == 3 && (string)verify["outcome"] == "partial",
            "verify: 5 checked (a modified row checks nothing), 3 landed, partial");
        var m0 = (Dictionary<string, object>)mism[0];
        Check((string)m0["id"] == "10" && (string)m0["uniqueId"] == "u-10" && (string)m0["field"] == "Length" && (double)m0["expected"] == 3500.0
            && (double)m0["actual"] == 3000.0, "verify: a value Revit put back is a mismatch, with expected and actual");
        var m1 = (Dictionary<string, object>)mism[1];
        Check((string)m1["id"] == "13" && (string)m1["field"] == "exists" && (bool)m1["expected"] && !(bool)m1["actual"],
            "verify: a created element that is gone after the commit (a join took it) is a mismatch");
        Check((string)WriteCheck.Compare(expected.Take(1), read)["outcome"] == "verified", "verify: all landed, verified");
        Check((string)WriteCheck.Compare(new List<WriteCheck.Expect>(), read)["outcome"] == "not_checked"
            && (int)WriteCheck.Compare(null, read)["checked"] == 0, "verify: nothing to check, not_checked");
        Check((string)WriteCheck.Compare(new[] { new WriteCheck.Expect { Id = 99, Field = "Mark", Expected = V("A", "\"A\"") } }, read)["outcome"] == "partial",
            "verify: a value on an element that no longer exists did not land");
        Check((string)WriteCheck.Compare(new[] { new WriteCheck.Expect { Id = 11, Field = "Comments", Expected = V(null, "null") } }, read)["outcome"] == "verified",
            "verify: a value meant to be empty matches a missing field");
        var bigOff = new List<WriteCheck.Expect>();
        for (int i = 0; i < 300; i++) bigOff.Add(new WriteCheck.Expect { Id = 10, Field = "Mark", Expected = V("Z", "\"Z\"") });
        Dictionary<string, object> big = WriteCheck.Compare(bigOff, read);
        Check((int)big["checked"] == 300 && ((List<object>)big["mismatched"]).Count == WriteCheck.MaxMismatched, "verify: at most MaxMismatched listed, checked counts all");

        var before = new Dictionary<long, IDictionary<string, WriteCheck.Value>>
        {
            [10] = new Dictionary<string, WriteCheck.Value> { ["Mark"] = V("A", "\"A\""), ["Length"] = V(3000.0, "3000") },
            [11] = new Dictionary<string, WriteCheck.Value> { ["Mark"] = V("B", "\"B\"") },
        };
        var intended = new Dictionary<long, IDictionary<string, WriteCheck.Value>>
        {
            [10] = new Dictionary<string, WriteCheck.Value> { ["Mark"] = V("A", "\"A\""), ["Length"] = V(3500.0, "3500"), ["Comments"] = V("x", "\"x\"") },
            [11] = null,
            [14] = new Dictionary<string, WriteCheck.Value> { ["Mark"] = V("N", "\"N\"") },
        };
        List<WriteCheck.Expect> changed = WriteCheck.Changed(before, intended, new Dictionary<long, string> { [10] = "u-10" });
        Check(changed.Count == 3 && changed[0].Field == "Comments" && changed[1].Field == "Length" && changed[0].UniqueId == "u-10"
            && changed[2].Id == 11 && changed[2].Field == "exists" && changed[2].Expected.Key == "false",
            "expected values: only what the call changed, and a delete as exists false (elements not there before are left out)");

        // 6 wire protocol 1: the auth token
        string tok = Auth.NewToken();
        Check(Regex.IsMatch(tok, "^[0-9a-f]{64}$") && tok != Auth.NewToken(), "auth token: 64 hex, random");
        Check(Auth.IsWellFormed(tok) && !Auth.IsWellFormed("abc") && !Auth.IsWellFormed(new string('g', 64)) && !Auth.IsWellFormed(null), "auth token shape");
        Auth.Stop();
        Check(!Auth.Check(tok), "no token set: every request refused");
        Auth.UseForTest(tok);
        Check(Auth.Check(tok) && Auth.Check(" " + tok + "\n"), "right token accepted (surrounding spaces ignored)");
        Check(!Auth.Check(tok.Substring(1) + "0") && !Auth.Check(tok.ToUpperInvariant() + "x") && !Auth.Check("") && !Auth.Check(null) && !Auth.Check(42),
            "wrong, empty, missing or non-text token refused");
        Check(Auth.SameText("ab", "ab") && !Auth.SameText("ab", "abc") && !Auth.SameText("ab", "ac") && !Auth.SameText(null, "a"), "constant-time compare");
        string dir = Path.Combine(Path.GetTempPath(), "t3labrevit_auth_" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(dir, "T3LabRevit", "auth_token");
        try
        {
            string first = Auth.Start(file, keepExisting: false);
            Check(File.ReadAllText(file) == first && Auth.Check(first), "start writes a new token to the file (folder created)");
            string kept = Auth.Start(file, keepExisting: true);
            Check(kept == first && File.ReadAllText(file) == first, "another window running: the token in the file stays");
            string fresh = Auth.Start(file, keepExisting: false);
            Check(fresh != first && File.ReadAllText(file) == fresh && !Auth.Check(first) && Auth.Check(fresh), "alone: a new token replaces the old one");
            File.WriteAllText(file, "garbage");
            string repaired = Auth.Start(file, keepExisting: true);
            Check(Auth.IsWellFormed(repaired) && File.ReadAllText(file) == repaired, "a malformed file is replaced even when keeping");
            Check(Directory.GetFiles(Path.GetDirectoryName(file)).Length == 1, "no temporary file left behind");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
            Auth.Stop();
        }
        Check(!Auth.OtherInstanceAnswers(1, 0), "empty port range: no other instance");
        Check(FakeInstance("{\"id\":0,\"result\":{\"app\":\"T3LabRevit\",\"protocol\":1}}"), "another T3LabRevit answers: token file kept");
        Check(!FakeInstance("{\"id\":0,\"result\":{\"app\":\"T3LabCAD\"}}"), "something else answers: not ours");
        int closed = FreePort();
        Check(!Auth.OtherInstanceAnswers(closed, closed), "closed port: no other instance");

        // 7 static check of send_code_to_revit code (ScriptCheck.cs)
        Check(ScriptCheck.Find("el = doc.GetElement(eid(1001))\nel.LookupParameter(\"Comments\").Set(\"x\")\nresult = re.compile(\"a\")", null).Count == 0,
            "script: plain model code passes (re.compile is not compile)");
        Check(Codes("t = Transaction(doc, \"x\")\nt.Start()") == "own_transaction@1", "script: its own Transaction is refused");
        Check(Codes("x = 1\nwith DB.SubTransaction(doc) as s:\n    pass") == "own_transaction@2", "script: a SubTransaction too, on its line");
        Check(Codes("g = TransactionGroup(doc, 'g')") == "own_transaction@1", "script: a TransactionGroup too");
        Check(Codes("# t = Transaction(doc)\ns = \"Transaction(doc)\"\nst = TransactionStatus.Started") == "",
            "script: a Transaction in a comment, a string or TransactionStatus is not one");
        Check(Codes("import os, socket") == "network@1", "script: import socket is refused");
        Check(Codes("from urllib.request import urlopen") == "network@1", "script: from urllib import is refused");
        Check(Codes("from System import Net") == "network@1", "script: from System import Net is refused");
        Check(Codes("clr.AddReference(\"System.Net.Http\")") == "network@1", "script: a System.Net assembly is refused");
        Check(Codes("wc = WebClient()") == "network@1", "script: WebClient is refused");
        Check(Codes("exec(\"x = 1\")") == "dynamic_code@1" && Codes("m = __import__(\"so\" + \"cket\")") == "dynamic_code@1"
            && Codes("import importlib") == "dynamic_code@1", "script: exec, __import__ and importlib are refused");
        Check(Codes("doc.Delete(eid(5))") == "delete_undeclared@1", "script: a delete without risk=destructive is refused");
        Check(ScriptCheck.Find("doc.Delete(eid(5))", "destructive").Count == 0, "script: a delete with risk=destructive passes the check");
        Check(Codes("f = open(\"C:/a.txt\", \"w\")") == "side_effect@1", "script: a file opened for writing is a side effect");
        Check(Codes("f = open(\"C:/a.txt\")\ng = open(p, 'rb')") == "", "script: a file opened for reading is not");
        Check(Codes("File.Delete(p)") == "side_effect@1", "script: File.Delete is a side effect, not an element delete");
        Check(Codes("doc.SaveAs(p)") == "side_effect@1" && Codes("import subprocess") == "side_effect@1", "script: saving and starting a process are side effects");
        Check(ScriptCheck.Blocking("open(p, 'w')", null, false) == null && ScriptCheck.Blocking("open(p, 'w')", null, true)?.Code == "side_effect",
            "script: a side effect stops a dry run only");
        Check(ScriptCheck.Blocking("import socket", null, false)?.Code == "network", "script: a refusal stops the call too");
        Check(Codes("s = \"\"\"\nimport socket\nTransaction(\n\"\"\"\nimport ssl") == "network@5",
            "script: a triple-quoted string is text, and lines after it keep their numbers");
        ScriptFinding f3 = ScriptCheck.Blocking("a = 1\n\nimport socket", null, false);
        Check(f3 != null && f3.Line == 3 && ScriptCheck.Message(f3).Contains("line 3") && ScriptCheck.Message(f3).Contains("Nothing was run"),
            "script: the refusal names the line and says nothing ran");

        Console.WriteLine(_fail == 0 ? "all ok" : _fail + " failure(s)");
        return _fail;
    }
}
