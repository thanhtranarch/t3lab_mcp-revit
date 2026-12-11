using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace T3LabRevit.Core
{
    /// <summary>
    /// Review before apply, the part without the Revit API (tests/preview_test runs it anywhere): the canonical hash of a
    /// call's arguments, the change counter of each open model, and the store of preview tokens.
    /// A dry run of a write tool issues a token bound to the tool, the hash of its arguments, the model and the model's
    /// change counter; the apply call redeems it once, before it expires, and only while all four still match.
    /// docs/review-before-apply.md has the contract.
    /// </summary>
    internal static class ArgsHash
    {
        /// <summary>
        /// Arguments the token does not cover: the preview switches, the document pin (the model is bound on its own) and the delete
        /// guard's allow_delete (an apply by token already allows what its preview showed).
        /// </summary>
        public static readonly string[] Ignored = { "dry_run", "preview_token", "revit_document", "allow_delete" };

        /// <summary>SHA-256 (hex) of the canonical JSON of the arguments without the ignored ones.</summary>
        public static string Of(IDictionary<string, object> args) => Sha256Hex(Canonical(args));

        /// <summary>
        /// Canonical JSON: object keys lower-cased (tool arguments are case-insensitive) and sorted ordinally, null members
        /// left out, numbers written the same whatever their CLR type (1 and 1.0 match; the text "1" stays apart from the number 1).
        /// </summary>
        public static string Canonical(IDictionary<string, object> args)
        {
            var sb = new StringBuilder();
            var top = new Dictionary<string, object>(StringComparer.Ordinal);
            if (args != null)
                foreach (KeyValuePair<string, object> kv in args)
                    if (!Ignored.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) top[kv.Key] = kv.Value;
            Write(sb, top);
            return sb.ToString();
        }

        static void Write(StringBuilder sb, object v)
        {
            switch (v)
            {
                case null: sb.Append("null"); return;
                case string s: Str(sb, s); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case IDictionary<string, object> d:
                {
                    var keys = new SortedDictionary<string, object>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, object> kv in d)
                        if (kv.Value != null) keys[kv.Key.ToLowerInvariant()] = kv.Value;
                    sb.Append('{');
                    bool first = true;
                    foreach (KeyValuePair<string, object> kv in keys)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Str(sb, kv.Key);
                        sb.Append(':');
                        Write(sb, kv.Value);
                    }
                    sb.Append('}');
                    return;
                }
                case IEnumerable list:
                {
                    sb.Append('[');
                    bool first = true;
                    foreach (object item in list)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        Write(sb, item);
                    }
                    sb.Append(']');
                    return;
                }
            }
            if (v is byte || v is sbyte || v is short || v is ushort || v is int || v is uint || v is long || v is ulong || v is decimal ||
                v is float || v is double)
            {
                sb.Append(Number(v));
                return;
            }
            Str(sb, Convert.ToString(v, CultureInfo.InvariantCulture));
        }

        /// <summary>A number in one spelling: integers as integers, others as decimal without trailing zeros (1.50 and 1.5 match).</summary>
        static string Number(object v)
        {
            if (v is double d && (double.IsNaN(d) || double.IsInfinity(d))) return d.ToString("R", CultureInfo.InvariantCulture);
            if (v is float f && (float.IsNaN(f) || float.IsInfinity(f))) return f.ToString("R", CultureInfo.InvariantCulture);
            decimal m;
            try { m = Convert.ToDecimal(v, CultureInfo.InvariantCulture); }
            catch (OverflowException) { return Convert.ToDouble(v, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture); }
            string s = m.ToString(CultureInfo.InvariantCulture);
            if (s.IndexOf('.') >= 0) s = s.TrimEnd('0').TrimEnd('.');
            return s == "-0" ? "0" : s;
        }

        static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            sb.Append('"');
        }

        public static string Sha256Hex(string text)
        {
            using (SHA256 sha = SHA256.Create())
                return Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        public static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    /// <summary>
    /// The change counter of each open model, fed by Revit's DocumentChanged (every commit, undo and redo, by anyone) and
    /// by reload / sync events. A model seen for the first time, or again after it was closed, gets a new generation, so a
    /// token never survives closing and reopening a model. Thread-safe.
    /// </summary>
    internal sealed class DocStates
    {
        sealed class State
        {
            public string Generation;
            public long Changes;
        }

        readonly object _gate = new object();
        readonly Dictionary<string, State> _docs = new Dictionary<string, State>(StringComparer.OrdinalIgnoreCase);

        State Get(string key)
        {
            if (!_docs.TryGetValue(key ?? "", out State s))
            {
                s = new State { Generation = Guid.NewGuid().ToString("N") };
                _docs[key ?? ""] = s;
            }
            return s;
        }

        /// <summary>"generation:changes": equal strings mean the model did not change in between.</summary>
        public string Current(string key)
        {
            lock (_gate)
            {
                State s = Get(key);
                return s.Generation + ":" + s.Changes.ToString(CultureInfo.InvariantCulture);
            }
        }

        public void Changed(string key)
        {
            lock (_gate) Get(key).Changes++;
        }

        /// <summary>Closed (or renamed by Save As): its tokens can never match again.</summary>
        public void Forget(string key)
        {
            lock (_gate) _docs.Remove(key ?? "");
        }
    }

    /// <summary>Why a preview_token was refused (the "reason" of the stale_preview refusal).</summary>
    internal enum PreviewRefusal
    {
        None,
        /// <summary>Not a token this add-in issued (wrong shape, or Revit / the add-in restarted since).</summary>
        Unknown,
        Expired,
        /// <summary>Single use: already applied, or refused once.</summary>
        Used,
        ToolMismatch,
        ArgumentsChanged,
        DocumentMismatch,
        DocumentChanged,
    }

    /// <summary>What a dry run stored with its token: what it was for, and the change list to give back on apply.</summary>
    internal sealed class PreviewTicket
    {
        public string Token, Tool, ArgsHash, DocKey, DocTitle, DocState;
        public DateTime ExpiresUtc;
        /// <summary>The preview's change rows (opaque here; Preview.cs fills and reads them).</summary>
        public object Payload;
    }

    /// <summary>Tokens issued by dry runs: opaque ("pv1:" + 64 hex, random), single use, short-lived, kept in memory only.</summary>
    internal sealed class PreviewTokens
    {
        public const string Prefix = "pv1:";
        /// <summary>How long a preview can be applied: long enough to review a change list, short enough to stay current.</summary>
        public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(15);
        public const int DefaultCapacity = 200;

        readonly object _gate = new object();
        readonly Dictionary<string, PreviewTicket> _live = new Dictionary<string, PreviewTicket>(StringComparer.Ordinal);
        readonly LinkedList<string> _order = new LinkedList<string>();
        /// <summary>Tokens redeemed, refused or expired recently, so a second try says why rather than "unknown".</summary>
        readonly Dictionary<string, PreviewRefusal> _spent = new Dictionary<string, PreviewRefusal>(StringComparer.Ordinal);
        readonly Queue<string> _spentOrder = new Queue<string>();
        readonly Func<DateTime> _now;

        public TimeSpan Ttl { get; }
        public int Capacity { get; }

        public PreviewTokens(TimeSpan? ttl = null, int capacity = DefaultCapacity, Func<DateTime> utcNow = null)
        {
            Ttl = ttl ?? DefaultTtl;
            Capacity = Math.Max(1, capacity);
            _now = utcNow ?? (() => DateTime.UtcNow);
        }

        public int Count
        {
            get { lock (_gate) return _live.Count; }
        }

        /// <summary>A new token for this tool, argument hash and model state. The oldest token goes when the store is full.</summary>
        public PreviewTicket Issue(string tool, string argsHash, string docKey, string docTitle, string docState, object payload)
        {
            var bytes = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var t = new PreviewTicket
            {
                Token = Prefix + ArgsHash.Hex(bytes),
                Tool = tool, ArgsHash = argsHash, DocKey = docKey, DocTitle = docTitle, DocState = docState,
                ExpiresUtc = _now() + Ttl, Payload = payload,
            };
            lock (_gate)
            {
                Sweep();
                while (_live.Count >= Capacity && _order.First != null)
                {
                    _live.Remove(_order.First.Value);
                    _order.RemoveFirst();
                }
                _live[t.Token] = t;
                _order.AddLast(t.Token);
            }
            return t;
        }

        /// <summary>
        /// Redeems a token for an apply call. Whatever the outcome the token is spent: a refused apply needs a new dry run.
        /// Returns None and the ticket when tool, arguments, model and the model's state all match and it has not expired.
        /// </summary>
        public PreviewRefusal Redeem(string token, string tool, string argsHash, string docKey, string docState, out PreviewTicket ticket)
        {
            ticket = null;
            if (string.IsNullOrEmpty(token)) return PreviewRefusal.Unknown;
            lock (_gate)
            {
                if (!_live.TryGetValue(token, out PreviewTicket t))
                    return _spent.TryGetValue(token, out PreviewRefusal why) ? why : PreviewRefusal.Unknown;
                _live.Remove(token);
                _order.Remove(token);
                Spend(token, PreviewRefusal.Used);
                ticket = t;
                if (_now() > t.ExpiresUtc) return PreviewRefusal.Expired;
                if (!string.Equals(t.Tool, tool, StringComparison.Ordinal)) return PreviewRefusal.ToolMismatch;
                if (!string.Equals(t.DocKey, docKey, StringComparison.OrdinalIgnoreCase)) return PreviewRefusal.DocumentMismatch;
                if (!string.Equals(t.ArgsHash, argsHash, StringComparison.Ordinal)) return PreviewRefusal.ArgumentsChanged;
                if (!string.Equals(t.DocState, docState, StringComparison.Ordinal)) return PreviewRefusal.DocumentChanged;
                return PreviewRefusal.None;
            }
        }

        /// <summary>Drops every token of a model (closed or saved under another name): a later apply hears model_changed.</summary>
        public void ForgetDocument(string docKey)
        {
            lock (_gate)
            {
                foreach (string k in _live.Where(kv => string.Equals(kv.Value.DocKey, docKey, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
                {
                    _live.Remove(k);
                    _order.Remove(k);
                    Spend(k, PreviewRefusal.DocumentChanged);
                }
            }
        }

        void Sweep()
        {
            DateTime now = _now();
            foreach (string k in _live.Where(kv => now > kv.Value.ExpiresUtc).Select(kv => kv.Key).ToList())
            {
                _live.Remove(k);
                _order.Remove(k);
                Spend(k, PreviewRefusal.Expired);
            }
        }

        void Spend(string token, PreviewRefusal why)
        {
            if (_spent.ContainsKey(token)) return;
            _spent[token] = why;
            _spentOrder.Enqueue(token);
            while (_spentOrder.Count > Capacity * 4) _spent.Remove(_spentOrder.Dequeue());
        }

        /// <summary>The words of the "reason" field.</summary>
        public static string Reason(PreviewRefusal r)
        {
            switch (r)
            {
                case PreviewRefusal.Unknown: return "unknown_token";
                case PreviewRefusal.Expired: return "expired";
                case PreviewRefusal.Used: return "already_used";
                case PreviewRefusal.ToolMismatch: return "other_tool";
                case PreviewRefusal.ArgumentsChanged: return "arguments_changed";
                case PreviewRefusal.DocumentMismatch: return "other_document";
                case PreviewRefusal.DocumentChanged: return "model_changed";
                default: return "ok";
            }
        }
    }
}
