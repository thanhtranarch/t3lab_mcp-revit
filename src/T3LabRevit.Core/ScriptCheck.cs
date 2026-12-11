using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace T3LabRevit.Core
{
    /// <summary>One thing the static check found in send_code_to_revit code: a reason code, plain words, and the line.</summary>
    public sealed class ScriptFinding
    {
        public string Code;
        public string Reason;
        /// <summary>1-based line in the code.</summary>
        public int Line;
        /// <summary>
        /// True: the code may run, but not as a dry run, because a roll back undoes only the model (a file written, a
        /// process started). False: the code is refused before it runs, dry run or not.
        /// </summary>
        public bool DryRunOnly;
    }

    /// <summary>
    /// Static check of send_code_to_revit code before Revit runs it (docs/review-before-apply.md, "Python code"). No Revit
    /// API, so tests/preview_test runs it anywhere.
    ///
    /// Refused, dry run or not:
    /// - own_transaction: the code opens a Transaction, SubTransaction or TransactionGroup. The add-in owns the transaction
    ///   (one Undo step, the delete guard, the dry run's roll back); code that commits its own escapes all three.
    /// - network: the code imports a network module (socket, urllib, http, requests ...) or uses System.Net. Model data
    ///   must not leave the machine from inside Revit.
    /// - dynamic_code: __import__, importlib, exec, eval or compile. They would hide the two above from this check.
    /// - delete_undeclared: .Delete( while the call does not say risk="destructive". A delete is declared, never a side
    ///   effect the user did not see coming (the delete guard still asks for allow_delete or a reviewed preview).
    ///
    /// Not on a dry run (dry_run_unsupported; the call itself may run after the user agreed):
    /// - side_effect: writing, moving or deleting files, starting a process, saving, exporting or synchronizing. A roll
    ///   back undoes the model, not these.
    ///
    /// Best effort: it reads the code as text, after taking out comments (and, for names, the text inside strings). Code
    /// written to get around it (getattr with built names, a module that imports another) is not caught here; that is
    /// why send_code_to_revit stays in the experimental tier and every call still goes through the delete guard.
    /// </summary>
    public static class ScriptCheck
    {
        public const string RiskArg = "risk";
        public const string Destructive = "destructive";
        public const string ScriptRefusedCode = "script_refused";

        static readonly string[] NetworkModules =
        {
            "socket", "socketserver", "ssl", "urllib", "urllib2", "urllib3", "http", "httplib", "requests", "httpx", "aiohttp",
            "ftplib", "smtplib", "poplib", "imaplib", "telnetlib", "nntplib", "xmlrpc", "xmlrpclib", "asyncio", "websocket",
            "websockets", "paramiko",
        };

        static readonly Regex Import = new Regex(@"^[ \t]*(?:from[ \t]+([\w.]+)[ \t]+import[ \t]+(.+)|import[ \t]+(.+))$", RegexOptions.Multiline);
        static readonly Regex OwnTransaction = new Regex(@"(?<![\w])(?:Sub)?Transaction(?:Group)?\s*\(");
        static readonly Regex DotNetNetwork = new Regex(@"\bSystem\s*\.\s*Net\b|(?<![\w])(?:WebClient|HttpClient|WebRequest|HttpWebRequest|FtpWebRequest|TcpClient|TcpListener|UdpClient|SmtpClient|Socket)\b");
        static readonly Regex NetReference = new Regex(@"AddReference\w*\s*\(\s*[rRuU]?['""]System\.Net");
        static readonly Regex Dynamic = new Regex(@"(?<![\w.])(?:__import__|exec|eval|compile)\s*\(|\bimportlib\b");
        static readonly Regex Delete = new Regex(@"(?<!\b(?:File|Directory)\s*)\.\s*Delete\s*\(");
        static readonly Regex OpenForWrite = new Regex(@"(?<![\w])(?:open|io\s*\.\s*open|codecs\s*\.\s*open)\s*\(([^\n]*)");
        static readonly Regex WriteMode = new Regex(@"['""][rbtU]*[wax+][rbtU+]*['""]");
        static readonly Regex FileCall = new Regex(
            @"\b(?:File|Directory)\s*\.\s*(?:Write\w*|Append\w*|Create\w*|Delete|Move|Copy|Replace|SetAttributes|Encrypt|Decrypt)\s*\(" +
            @"|\bos\s*\.\s*(?:remove|unlink|rename|renames|replace|rmdir|removedirs|mkdir|makedirs|system|startfile|popen|spawn\w*|exec\w*|kill|chmod|truncate)\s*\(" +
            @"|\bshutil\b|\bsubprocess\b|\bProcess\s*\.\s*Start\s*\(" +
            @"|\.\s*(?:SaveAs|Save|Export\w*|SynchronizeWithCentral|SaveToProjectAsImage)\s*\(");

        /// <summary>Everything the check finds, in the order of the code.</summary>
        public static List<ScriptFinding> Find(string code, string risk)
        {
            var found = new List<ScriptFinding>();
            if (string.IsNullOrEmpty(code)) return found;
            string text = Strip(code, false);   // comments out, strings kept (file modes, AddReference names)
            string bare = Strip(code, true);    // comments and string contents out (names only)

            foreach (Match m in OwnTransaction.Matches(bare))
                found.Add(Make(bare, m.Index, "own_transaction",
                    "it opens its own " + m.Value.TrimEnd('(', ' ', '\t') + ". The add-in runs the code in one transaction (transaction=true, one Undo step), or with none for reading (transaction=false)", false));

            foreach (Match m in Import.Matches(bare))
            {
                var modules = new List<string>();
                if (m.Groups[1].Success)
                {
                    string from = m.Groups[1].Value;
                    modules.Add(from);
                    foreach (string n in Names(m.Groups[2].Value)) modules.Add(from + "." + n);
                }
                else modules.AddRange(Names(m.Groups[3].Value));
                string net = modules.FirstOrDefault(IsNetwork);
                if (net != null) found.Add(Make(bare, m.Index, "network", "it imports " + net + ", a network module", false));
                else if (modules.Any(x => Root(x) == "importlib"))
                    found.Add(Make(bare, m.Index, "dynamic_code", "it imports importlib, which loads modules this check cannot see", false));
            }
            foreach (Match m in DotNetNetwork.Matches(bare))
                found.Add(Make(bare, m.Index, "network", "it uses " + Regex.Replace(m.Value, @"\s+", "") + ", which reaches the network", false));
            foreach (Match m in NetReference.Matches(text))
                found.Add(Make(text, m.Index, "network", "it loads a System.Net assembly, which reaches the network", false));

            foreach (Match m in Dynamic.Matches(bare))
            {
                if (m.Value == "importlib" && found.Any(f => f.Code == "dynamic_code" && f.Line == LineOf(bare, m.Index))) continue;
                found.Add(Make(bare, m.Index, "dynamic_code",
                    "it runs code built at run time (" + m.Value.TrimEnd('(', ' ', '\t') + "), which this check cannot see", false));
            }

            if (!string.Equals(risk, Destructive, StringComparison.OrdinalIgnoreCase))
                foreach (Match m in Delete.Matches(bare))
                    found.Add(Make(bare, m.Index, "delete_undeclared",
                        "it deletes elements (.Delete) and the call does not say risk=destructive", false));

            foreach (Match m in OpenForWrite.Matches(text))
            {
                string rest = m.Groups[1].Value;
                if (WriteMode.IsMatch(rest) || Regex.IsMatch(rest, @"\bmode\s*=\s*[^'""\s]"))
                    found.Add(Make(text, m.Index, "side_effect", "it opens a file for writing", true));
            }
            foreach (Match m in FileCall.Matches(bare))
                found.Add(Make(bare, m.Index, "side_effect",
                    "it calls " + Regex.Replace(m.Value, @"\s+", "").TrimEnd('(').TrimStart('.') + ", which a roll back does not undo", true));

            return found
                .GroupBy(f => f.Code + ":" + f.Line).Select(g => g.First())
                .OrderBy(f => f.Line).ThenBy(f => f.DryRunOnly).ToList();
        }

        /// <summary>
        /// The finding that stops this call, or null: a refusal stops any call; a side effect stops only a dry run (the
        /// caller answers dry_run_unsupported for that one).
        /// </summary>
        public static ScriptFinding Blocking(string code, string risk, bool dryRun) =>
            Find(code, risk).FirstOrDefault(f => !f.DryRunOnly || dryRun);

        /// <summary>The message of a refusal: the reason, the line, and that nothing ran.</summary>
        public static string Message(ScriptFinding f) => f.DryRunOnly
            ? "send_code_to_revit cannot dry-run this code: " + f.Reason + " (line " + f.Line + "). Nothing was run."
            : "send_code_to_revit refused this code: " + f.Reason + " (line " + f.Line + "). Nothing was run.";

        /// <summary>What an agent can do about it.</summary>
        public static string Hint(ScriptFinding f)
        {
            switch (f.Code)
            {
                case "own_transaction": return "Remove the Transaction from the code and call with transaction=true: the code already runs inside one.";
                case "network": return "Code in Revit does not reach the network. Fetch what you need outside Revit and pass it in the code.";
                case "dynamic_code": return "Write the code out plainly, without exec, eval, compile, __import__ or importlib.";
                case "delete_undeclared": return "If the code is meant to delete, say risk=destructive, preview it with dry_run=true and let the user review the deletes.";
                default: return "Call it without dry_run after the user agreed: a dry run cannot undo files written or processes started.";
            }
        }

        // ---------------------------------------------------------------- reading Python as text

        /// <summary>
        /// The code with comments blanked out, and with the text inside strings blanked too when blankStrings is set. Lines
        /// and positions stay where they were (every blanked character becomes a space, newlines stay).
        /// </summary>
        public static string Strip(string code, bool blankStrings)
        {
            var sb = new StringBuilder(code.Length);
            int i = 0, n = code.Length;
            while (i < n)
            {
                char c = code[i];
                if (c == '#')
                {
                    while (i < n && code[i] != '\n') { sb.Append(' '); i++; }
                    continue;
                }
                if (c == '\'' || c == '"')
                {
                    bool triple = i + 2 < n && code[i + 1] == c && code[i + 2] == c;
                    string close = triple ? new string(c, 3) : c.ToString();
                    sb.Append(close);
                    i += close.Length;
                    while (i < n)
                    {
                        if (code[i] == '\\' && i + 1 < n)
                        {
                            Keep(sb, code[i], blankStrings);
                            Keep(sb, code[i + 1], blankStrings);
                            i += 2;
                            continue;
                        }
                        if (string.CompareOrdinal(code, i, close, 0, close.Length) == 0)
                        {
                            sb.Append(close);
                            i += close.Length;
                            break;
                        }
                        if (!triple && code[i] == '\n') break;   // an unclosed string ends at the line, as Python would refuse it
                        Keep(sb, code[i], blankStrings);
                        i++;
                    }
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        static void Keep(StringBuilder sb, char c, bool blank) => sb.Append(c == '\n' ? '\n' : blank ? ' ' : c);

        static IEnumerable<string> Names(string list) =>
            list.Replace("(", " ").Replace(")", " ").Replace("\\", " ").Split(',')
                .Select(p => p.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
                .Where(p => !string.IsNullOrEmpty(p) && p != "*");

        static string Root(string module) => module.Split('.')[0].Trim();

        static bool IsNetwork(string module) =>
            NetworkModules.Contains(Root(module)) ||
            Regex.IsMatch(module, @"^System\s*\.\s*Net(?:\.|$)");

        static int LineOf(string s, int index)
        {
            int line = 1;
            for (int i = 0; i < index && i < s.Length; i++) if (s[i] == '\n') line++;
            return line;
        }

        static ScriptFinding Make(string s, int index, string code, string reason, bool dryRunOnly) =>
            new ScriptFinding { Code = code, Reason = reason, Line = LineOf(s, index), DryRunOnly = dryRunOnly };
    }
}
