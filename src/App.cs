using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitAgent
{
    public sealed class App : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication app)
        {
            // Panel on the Add-Ins tab (a custom tab would not activate reliably in Revit 2027 testing).
            var panel = app.CreateRibbonPanel("Design Agent");
            var path = Assembly.GetExecutingAssembly().Location;
            var dir = System.IO.Path.GetDirectoryName(path)!;
            System.Windows.Media.ImageSource? Icon(string f)
            {
                var p = System.IO.Path.Combine(dir, f);
                return System.IO.File.Exists(p) ? new System.Windows.Media.Imaging.BitmapImage(new Uri(p)) : null;
            }
            panel.AddItem(new PushButtonData("AskAgent", "Ask the\nagent", path, typeof(AskCommand).FullName)
            {
                ToolTip = "Ask a compliance question about the open model (Approved Documents K, M1, O).",
                LargeImage = Icon("ask32.png"), Image = Icon("ask16.png")
            });
            panel.AddItem(new PushButtonData("DemoModel", "Build demo\nmodel", path, typeof(DemoModelCommand).FullName)
            {
                ToolTip = "Adds a hall with doors of four widths, rooms and a stair to an empty project, for testing.",
                LargeImage = Icon("demo32.png"), Image = Icon("demo16.png")
            });
            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication app) => Result.Succeeded;
    }

    [Transaction(TransactionMode.Manual)]
    public sealed class AskCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
        {
            var uidoc = data.Application.ActiveUIDocument;
            if (uidoc == null) { message = "Open a project first."; return Result.Failed; }
            using var form = new AgentForm(uidoc);
            form.ShowDialog();
            return Result.Succeeded;
        }
    }

    /// <summary>
    /// Modal window: the agent runs inside the Revit API context, so its tools can read and write
    /// the model directly. A production version would be modeless and use ExternalEvent.
    /// </summary>
    public sealed class AgentForm : System.Windows.Forms.Form
    {
        readonly UIDocument _uidoc;
        readonly System.Windows.Forms.TextBox _q = new System.Windows.Forms.TextBox { Multiline = true, Height = 60, Dock = DockStyle.Top,
            Text = "Check every door and stair in this house against the Approved Documents." };
        readonly Button _go = new Button { Text = "Ask", Dock = DockStyle.Top, Height = 32 };
        readonly System.Windows.Forms.TextBox _log = new System.Windows.Forms.TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };
        readonly Label _status = new Label { Dock = DockStyle.Bottom, Height = 22 };

        public AgentForm(UIDocument uidoc)
        {
            _uidoc = uidoc;
            Text = "Design agent: building regulations";
            Width = 1100; Height = 760; StartPosition = FormStartPosition.CenterScreen; TopMost = true;
            Controls.Add(_log); Controls.Add(_go); Controls.Add(_q); Controls.Add(_status);
            _status.Text = Service.IsUp() ? $"Guidance service: {Service.BaseUrl}" : $"Guidance service NOT running at {Service.BaseUrl} (start run_service.bat)";
            _go.Click += (_, __) => Run();
        }

        void Write(string s) { _log.AppendText(s + Environment.NewLine); _log.Refresh(); }

        void Run()
        {
            _go.Enabled = false;
            Cursor = Cursors.WaitCursor;
            try
            {
                var tools = new RevitTools(_uidoc);
                var llm = new GeminiClient(GeminiClient.FindKey(),
                    Environment.GetEnvironmentVariable("GEMINI_MODEL") ?? "gemini-3.5-flash-lite");
                var agent = new AgentLoop(llm, tools) { OnTrace = Write };
                Write($"Q: {_q.Text}");
                var r = agent.Ask(_q.Text);
                Write("");
                Write(r.Error != null ? "ERROR: " + r.Error : "ANSWER: " + r.Answer);
                if (r.Citations.Any()) Write("Sources: " + string.Join(", ", r.Citations));
                if (r.DroppedCitations.Any()) Write("Removed (not seen in tool results): " + string.Join(", ", r.DroppedCitations));
                Write($"[{r.Steps} model turns]");
                try
                {
                    var log = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads",
                        $"revit_agent_run_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                    System.IO.File.WriteAllText(log, _log.Text);
                    Write("Transcript saved: " + log);
                }
                catch { }
                try
                {
                    var scene = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads",
                        $"revit_agent_scene_{DateTime.Now:yyyyMMdd_HHmmss}.json");
                    var json = SceneExport.Build(_uidoc.Document);
                    System.IO.File.WriteAllText(scene, json.ToJsonString());
                    Write($"3D results saved for the web viewer: {scene} ({json["triangles"]} triangles)");
                }
                catch (Exception e) { Write("3D export failed: " + e.Message); }
                Write(new string('-', 60));
            }
            catch (Exception e) { Write("ERROR: " + e.Message); }
            finally { _go.Enabled = true; Cursor = Cursors.Default; }
        }
    }
}
