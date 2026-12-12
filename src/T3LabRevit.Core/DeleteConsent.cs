using System;
using System.Collections.Generic;
using System.Linq;

namespace T3LabRevit.Core
{
    /// <summary>
    /// The delete guard, the part without the Revit API (tests/preview_test runs it anywhere). docs/delete-guard.md.
    ///
    /// A write may delete elements: the ones it was asked to delete (delete_elements names them, manage_types / manage_sheets /
    /// manage_material delete name theirs, purge_unused deletes what is unused), and others that go with them or that the call
    /// deletes on its own (doors with their wall, instances with their type, a doc.Delete in send_code_to_revit). Those others
    /// are hidden deletes: without allow_delete=true the call is rolled back and answers delete_needs_consent.
    /// A preview_token applies what its dry run showed, deletes included: those count as asked.
    /// </summary>
    internal static class DeleteConsent
    {
        /// <summary>The argument that allows the hidden deletes of a call, after the user agreed to them.</summary>
        public const string AllowArg = "allow_delete";

        public const string RefusalCode = "delete_needs_consent";

        /// <summary>Rows in a refusal (deleted_total counts them all).</summary>
        public const int MaxListed = 200;

        /// <summary>The deleted ids nobody asked for: not named by the call, not shown in the preview it applies.</summary>
        public static List<long> Unasked(IEnumerable<long> deleted, ICollection<long> asked, ICollection<long> reviewed, bool allowed)
        {
            if (allowed || deleted == null) return new List<long>();
            return deleted.Where(v => (asked == null || !asked.Contains(v)) && (reviewed == null || !reviewed.Contains(v)))
                .Distinct().OrderBy(v => v).ToList();
        }

        /// <summary>One deleted element as a refusal lists it.</summary>
        public sealed class Item
        {
            public long Id { get; set; }
            public string UniqueId { get; set; }
            public string Category { get; set; }
            public string Name { get; set; }
        }

        /// <summary>The refusal's details: deleted_total, by_category (most first) and the first elements.</summary>
        public static Dictionary<string, object> Details(IList<Item> items)
        {
            var byCategory = items.GroupBy(i => string.IsNullOrEmpty(i.Category) ? "(no category)" : i.Category)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => (object)new Dictionary<string, object> { ["category"] = g.Key, ["count"] = g.Count() })
                .ToList();
            return new Dictionary<string, object>
            {
                ["deleted_total"] = items.Count,
                ["by_category"] = byCategory,
                ["deleted"] = items.Take(MaxListed).Select(i => (object)new Dictionary<string, object>
                {
                    ["elementId"] = i.Id, ["uniqueId"] = i.UniqueId, ["category"] = i.Category, ["name"] = i.Name,
                }).ToList(),
            };
        }

        /// <summary>"3 elements (2 Doors, 1 Windows)" for the message.</summary>
        public static string Summary(IList<Item> items)
        {
            string parts = string.Join(", ", items.GroupBy(i => string.IsNullOrEmpty(i.Category) ? "(no category)" : i.Category)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Take(5).Select(g => g.Count() + " " + g.Key));
            int groups = items.Select(i => i.Category ?? "").Distinct().Count();
            if (groups > 5) parts += ", ...";
            return $"{items.Count} element{(items.Count == 1 ? "" : "s")} ({parts})";
        }
    }

    /// <summary>A write deleted elements nobody asked for; it was rolled back, nothing changed. Rpc answers delete_needs_consent.</summary>
    internal sealed class DeleteNeedsConsentException : Exception
    {
        public readonly List<DeleteConsent.Item> Items;
        public readonly string Tool;

        public DeleteNeedsConsentException(string tool, List<DeleteConsent.Item> items)
            : base($"{tool} would also delete {DeleteConsent.Summary(items)} that the call did not name. It was rolled back: nothing was changed.")
        {
            Tool = tool;
            Items = items;
        }
    }
}
