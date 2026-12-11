using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace T3LabRevit.Core
{
    /// <summary>
    /// The read-back after a write, the part without the Revit API (tests/preview_test runs it anywhere).
    /// docs/review-before-apply.md, "After every write".
    ///
    /// What a write meant to leave is compared with what the model holds after Revit committed it:
    /// - a preview_token apply: the values its dry run showed (the rows the user reviewed);
    /// - a direct write: the values the call left just before the commit (Revit's failure handling and regeneration
    ///   run at the commit and may undo or change them: a join that moves a wall back, a constraint that wins).
    /// Values are compared by their JSON text, as the change rows show them (tool units).
    /// </summary>
    internal static class WriteCheck
    {
        /// <summary>The field of a row that says whether the element exists (created: before false, after true).</summary>
        public const string ExistsField = "exists";

        /// <summary>A row with no values: the element changed, but it was not compared one by one.</summary>
        public const string ModifiedField = "modified";

        /// <summary>Mismatches listed in one answer (checked and matched count them all).</summary>
        public const int MaxMismatched = 200;

        /// <summary>One value as it was read: the shown value, and its JSON text that compares two of them.</summary>
        public sealed class Value
        {
            public object Shown { get; set; }
            public string Key { get; set; }
        }

        /// <summary>One value the write meant to leave on one element. Field "exists": Expected.Shown is true or false.</summary>
        public sealed class Expect
        {
            public long Id { get; set; }
            public string UniqueId { get; set; }
            public string Field { get; set; }
            public Value Expected { get; set; }
        }

        /// <summary>
        /// The verify block: {checked, matched, mismatched [{id, uniqueId, field, expected, actual}], outcome}.
        /// outcome "verified" when every checked value landed, "partial" when one did not, "not_checked" when there was
        /// nothing to check. <paramref name="read"/> gives an element's values now, or null when it no longer exists.
        /// </summary>
        public static Dictionary<string, object> Compare(IEnumerable<Expect> expected, Func<long, IDictionary<string, Value>> read)
        {
            int checkedCount = 0, matched = 0;
            var mismatched = new List<object>();
            var cache = new Dictionary<long, IDictionary<string, Value>>();
            IDictionary<string, Value> Now(long id)
            {
                if (!cache.TryGetValue(id, out IDictionary<string, Value> v)) cache[id] = v = read(id);
                return v;
            }
            foreach (Expect e in expected ?? Enumerable.Empty<Expect>())
            {
                if (e == null || string.IsNullOrEmpty(e.Field) || e.Field == ModifiedField) continue;
                IDictionary<string, Value> now = Now(e.Id);
                object actual;
                bool same;
                if (e.Field == ExistsField)
                {
                    bool want = e.Expected?.Shown is bool b && b;
                    actual = now != null;
                    same = want == (now != null);
                }
                else if (now == null)
                {
                    actual = "(element no longer exists)";
                    same = false;
                }
                else
                {
                    now.TryGetValue(e.Field, out Value v);
                    actual = v?.Shown;
                    same = (v?.Key ?? "null") == (e.Expected?.Key ?? "null");
                }
                checkedCount++;
                if (same) matched++;
                else if (mismatched.Count < MaxMismatched)
                    mismatched.Add(new Dictionary<string, object>
                    {
                        ["id"] = e.Id.ToString(CultureInfo.InvariantCulture),
                        ["uniqueId"] = e.UniqueId,
                        ["field"] = e.Field,
                        ["expected"] = e.Expected?.Shown,
                        ["actual"] = actual,
                    });
            }
            return new Dictionary<string, object>
            {
                ["checked"] = checkedCount,
                ["matched"] = matched,
                ["mismatched"] = mismatched,
                ["outcome"] = checkedCount == 0 ? "not_checked" : matched == checkedCount ? "verified" : "partial",
            };
        }

        /// <summary>
        /// What a direct write meant to leave: the fields whose value the call changed before the commit (before → intended),
        /// and "exists" false for an element the call deleted. <paramref name="intended"/> has a null entry for a deleted element.
        /// </summary>
        public static List<Expect> Changed(IDictionary<long, IDictionary<string, Value>> before, IDictionary<long, IDictionary<string, Value>> intended,
            IDictionary<long, string> uniqueIds = null)
        {
            var list = new List<Expect>();
            if (before == null || intended == null) return list;
            foreach (KeyValuePair<long, IDictionary<string, Value>> kv in intended.OrderBy(k => k.Key))
            {
                string uid = null;
                uniqueIds?.TryGetValue(kv.Key, out uid);
                if (!before.TryGetValue(kv.Key, out IDictionary<string, Value> was) || was == null) continue;
                if (kv.Value == null)
                {
                    list.Add(new Expect { Id = kv.Key, UniqueId = uid, Field = ExistsField, Expected = new Value { Shown = false, Key = "false" } });
                    continue;
                }
                foreach (KeyValuePair<string, Value> f in kv.Value.OrderBy(f => f.Key, StringComparer.Ordinal))
                {
                    was.TryGetValue(f.Key, out Value b);
                    if ((b?.Key ?? "null") == (f.Value?.Key ?? "null")) continue;
                    list.Add(new Expect { Id = kv.Key, UniqueId = uid, Field = f.Key, Expected = f.Value });
                }
            }
            return list;
        }
    }
}
