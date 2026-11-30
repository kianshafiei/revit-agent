using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace RevitAgent
{
    public sealed class AgentResult
    {
        public string Answer = "";
        public List<string> Citations = new List<string>();
        public List<string> DroppedCitations = new List<string>();
        public List<string> Trace = new List<string>();
        public int Steps;
        public string? Error;
    }

    /// <summary>Same loop as the Python agent: call tools until the model calls final_answer.</summary>
    public sealed class AgentLoop
    {
        public const string System = @"You are a design-checking assistant inside Autodesk Revit for UK architects.
Use the Revit tools to read the model, the check_* tools to test values against the Approved Documents,
and search_guidance when you need the wording of a clause.
Rules:
- First call project_location. Use its jurisdiction for every check. If it is unknown or looks unset, use the
  jurisdiction the user states; if they state none, say you cannot tell which regulations apply and stop.
- Never do the arithmetic yourself: every verdict must come from a check_* tool, called with the element_ids
  it applies to. flag_elements refuses elements that were not checked, or a status that contradicts the check.
- Apply each rule only to what it covers (e.g. a main-entrance rule applies to the main entrance door only).
- Never invent element ids or dimensions: use only values returned by tools.
- England dwellings: treat stairs as 'private' and doors as category M4(1) unless the user says otherwise.
- If the approach to a door is unknown, assume 'not head-on' (the stricter case) and say so.
- If a door's clear width is estimated rather than read from a parameter, flag it REVIEW, not PASS.
- After checking, call flag_elements once per result group (PASS / FAIL / REVIEW) with the clause in the note.
- Finish with final_answer: what was checked, what failed and why, citing paragraph ids from tool results.";

        readonly ILlm _llm;
        readonly RevitTools _tools;
        readonly int _maxSteps;
        public Action<string>? OnTrace;

        public AgentLoop(ILlm llm, RevitTools tools, int maxSteps = 14)
        {
            _llm = llm; _tools = tools; _maxSteps = maxSteps;
        }

        public AgentResult Ask(string question)
        {
            var res = new AgentResult();
            var contents = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = question })
            });
            var decl = RevitTools.Declarations();
            for (int step = 1; step <= _maxSteps; step++)
            {
                res.Steps = step;
                JsonObject turn;
                try { turn = _llm.Generate(contents, decl, System); }
                catch (Exception e) { res.Error = e.Message; return res; }
                contents.Add(turn.DeepClone());   // keep model turn as-is (thought signatures)
                var parts = turn["parts"] as JsonArray ?? new JsonArray();
                var calls = parts.Where(p => p?["functionCall"] != null).Select(p => p!["functionCall"]!).ToList();
                if (calls.Count == 0)
                {
                    res.Answer = string.Join(" ", parts.Select(p => p.Str("text"))).Trim();
                    return res;
                }
                var responses = new JsonArray();
                foreach (var fc in calls)
                {
                    var name = fc.Str("name");
                    var args = fc["args"];
                    Trace($"→ {name}({Short(args?.ToJsonString())})");
                    if (name == "final_answer")
                    {
                        res.Answer = args.Str("answer");
                        var cites = (args?["citations"] as JsonArray)?.Select(c => c?.ToString() ?? "").ToList() ?? new List<string>();
                        res.Citations = cites.Where(c => _tools.SeenSources.Contains(c)).ToList();
                        res.DroppedCitations = cites.Except(res.Citations).ToList();
                        return res;
                    }
                    JsonNode output;
                    try { output = _tools.Run(name, args); }
                    catch (Exception e) { output = new JsonObject { ["error"] = e.Message }; }
                    Trace($"   ← {Short(output.ToJsonString(), 160)}");
                    responses.Add(new JsonObject
                    {
                        ["functionResponse"] = new JsonObject { ["name"] = name, ["response"] = Wrap(output) }
                    });
                }
                contents.Add(new JsonObject { ["role"] = "user", ["parts"] = responses });
            }
            res.Error = "step limit reached";
            return res;

            void Trace(string s) { res.Trace.Add(s); OnTrace?.Invoke(s); }
        }

        static JsonNode Wrap(JsonNode n) => n is JsonObject ? n : new JsonObject { ["result"] = n.DeepClone() };
        static string Short(string? s, int n = 120) => s == null ? "" : s.Length <= n ? s : s.Substring(0, n) + "…";
    }
}
