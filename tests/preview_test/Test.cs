// Review before apply without the host: canonical argument hash, model change counter, preview tokens (single use,
// expiry, bound to tool / arguments / model / model state, capacity).
// dotnet run --project tests/preview_test   (exit code = number of failures)
using System;
using System.Collections.Generic;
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

        Console.WriteLine(_fail == 0 ? "all ok" : _fail + " failure(s)");
        return _fail;
    }
}
