using System.IO;
using System.Windows.Threading;

namespace AgentOrchestrator;

// --browser-script-smoke: the model's browser 'script' action on a local page (MainWindow.Browser.cs ScriptAsync): a field's
// value, an awaited promise, a thrown error, odd and unserializable values, a long value's cut, declarations kept between
// calls, the time limit (which must not stop the page's own next handler), the once-per-site approval under command
// permissions other than Allow All, a page that changes to another site during the approval, and the chat's tool row.
public partial class MainWindow
{
    internal async Task<bool> BrowserScriptSmoke()
    {
        var page = Path.Combine(AppSettings.DataRoot, "smoke-script.html");
        var other = Path.Combine(AppSettings.DataRoot, "smoke-script-other.html");
        var fresh = Path.Combine(AppSettings.DataRoot, "smoke-script-fresh.html");
        File.WriteAllText(page, "<input id=d value=\"10/21/2026\">");
        File.WriteAllText(other, "<p>another site");
        File.WriteAllText(fresh, "<p>not approved yet");
        var (permissions, choice, limit) = (_settings.CommandPermissions, _codeChoice, ScriptLimit);
        try
        {
            const string row = """{"action":"script","text":"","code":"1+1"}""";
            if (ToolBody.Match(row) is not { Success: true } body || JsonPrefix(row, body.Index + body.Length) != "1+1")
                return Fail("the chat's tool row does not show a script call's code");
            await BrowserAnswerAsync("open", new Uri(page).AbsoluteUri, true, 0, "");
            async Task<string> Run(string code) => (await BrowserAnswerAsync("script", "", false, 0, "", null, code)).Result;
            _settings.CommandPermissions = "all";
            var value = await Run("document.getElementById('d').value");
            var promised = await Run("await new Promise(r => setTimeout(() => r(42), 50))");
            var thrown = await Run("throw new Error('boom')");
            if (!value.EndsWith("SCRIPT RESULT:\n\"10/21/2026\"") || !promised.EndsWith("SCRIPT RESULT:\n42") || !thrown.StartsWith("ERROR: Error: boom"))
                return Fail($"script results: {value} | {promised} | {thrown}");
            var nan = await Run("NaN");
            var win = await Run("window");
            var node = await Run("document.body");
            var cut = await Run("({s: 'x'.repeat(500000)})");
            if (!nan.EndsWith("SCRIPT RESULT:\nNaN") || !win.StartsWith("ERROR: the result can't be turned into JSON") || !node.StartsWith("ERROR: the result can't be turned into JSON") ||
                !cut.EndsWith("x\n… [cut: 400000 of 500008 characters]"))
                return Fail($"script values: {nan} | {win} | {node} | {cut[..Math.Min(cut.Length, 300)]}");
            ScriptLimit = TimeSpan.FromSeconds(2);
            var stuck = await Run("setTimeout(() => window.flag = 1, 2500); await new Promise(() => {})");
            await Task.Delay(1500);
            var flag = await Run("window.flag");
            if (!stuck.StartsWith("ERROR: the script did not finish within 2 s") || !flag.EndsWith("SCRIPT RESULT:\n1"))
                return Fail($"script time limit: {stuck} | after it the page's timer: {flag}");
            ScriptLimit = limit;

            _settings.CommandPermissions = "ask";
            var (asked, answer) = (0, "deny");
            _codeChoice = title => { asked += title == "Allow scripts on this site?" ? 1 : 100; return answer; };
            var denied = await Run("1 + 1");
            answer = "allow";
            var allowed = await Run("1 + 1");
            var again = await Run("2 + 2");
            if (!denied.StartsWith("ERROR: the user declined scripts on file") || !allowed.EndsWith("SCRIPT RESULT:\n2") || !again.EndsWith("SCRIPT RESULT:\n4") || asked != 2)
                return Fail($"script approval: asked {asked}: {denied} | {allowed} | {again}");
            var defined = await Run("async function probe(x){ await new Promise(r=>setTimeout(r,50)); return {x, ok:true}; }");
            var probed = await Run("await probe('a')");
            await BrowserAnswerAsync("open", new Uri(page).AbsoluteUri, false, 0, "");
            var reloaded = await Run("await probe('a')");
            if (defined.StartsWith("ERROR") || !probed.EndsWith("SCRIPT RESULT:\n{\"x\":\"a\",\"ok\":true}") || !reloaded.StartsWith("ERROR: ReferenceError"))
                return Fail($"script declarations between calls: {defined} | {probed} | after a reload: {reloaded}");

            // The page goes to another site while the approval is up: the approved site's script must not run there.
            await BrowserAnswerAsync("open", new Uri(fresh).AbsoluteUri, false, 0, "");
            _codeChoice = _ =>
            {
                var core = _tab!.Web.CoreWebView2;
                var frame = new DispatcherFrame();
                void Done(object? s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e) => frame.Continue = false;
                core.NavigationCompleted += Done;
                core.Navigate(new Uri(other).AbsoluteUri);
                Dispatcher.PushFrame(frame);
                core.NavigationCompleted -= Done;
                return "allow";
            };
            var moved = await Run("window.ran = 1; 5");
            _settings.CommandPermissions = "all";
            var ran = await Run("[location.href, typeof window.ran]");
            if (moved != "ERROR: the page changed to another site before the script ran; open it again and retry" ||
                !ran.EndsWith($"SCRIPT RESULT:\n[\"{new Uri(other).AbsoluteUri}\",\"undefined\"]"))
                return Fail($"a page changed during the approval: {moved} | {ran}");
            return true;
        }
        finally
        {
            (_settings.CommandPermissions, _codeChoice, ScriptLimit) = (permissions, choice, limit);
            File.Delete(page);
            File.Delete(other);
            File.Delete(fresh);
        }

        static bool Fail(string why)
        {
            Console.Error.WriteLine("browser-script-smoke: " + why);
            return false;
        }
    }
}
