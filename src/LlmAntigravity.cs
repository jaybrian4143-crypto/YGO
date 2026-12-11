using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

// The player's own Antigravity CLI (agy), run once per decision in headless mode. Antigravity's terms (section 6)
// allow running the unmodified CLI headless from another program; the launcher never reads the CLI's sign-in.
// Verified 2026-12-08 with agy 1.5.26: no switch turns every tool off, so each run is fenced in by layers:
//  - a workspace agent with "tools: []", which removes the built-in tools (MCP tools stay offered to the model);
//  - session settings in strict mode that deny file, web, command and MCP tool permissions;
//  - a workspace PreToolUse hook that denies every tool call, including list_resources and search_web, which no
//    permission rule covers, and a PreInvocation hook that counts the model calls.
// Hooks fail open when they cannot run, so a reply is accepted only when the hook marker file shows exactly one model
// call and no tool call, the stream shows this agent in strict mode and nothing but text steps, and the run succeeded.
// Each run saves a conversation (about 600 KB) that is deleted by its id right after the run.
// .NET Framework writes the console encoding's preamble into a redirected stdin pipe as the process starts (a UTF-8 BOM
// where that encoding is UTF-8: a UTF-8 console, or Windows' system-wide UTF-8 option), and agy's stream-json reader
// rejects it. So the message goes into a file in the workspace and cmd.exe feeds that file to agy's stdin.
static class LlmAntigravity {
    public const string Route="antigravity", Agent="ygo-lan-duel";
    const string Settings="{\"agentMode\":\"\",\"toolPermission\":\"strict\",\"permissions\":{\"deny\":[\"read_file(*)\","+
        "\"write_file(*)\",\"read_url(*)\",\"execute_url(*)\",\"command(*)\",\"mcp(*)\"]}}";
    const string AgentFile="---\nname: "+Agent+"\ndescription: Answers a card game player's questions about the current duel in plain text.\n"+
        "tools: []\nmainAgent: true\nsubagent: false\ncommandExecutionPolicy: off\n---\n# System Prompt\n"+
        "You advise a card game player during a duel. The user message holds the rules for your answer, the player's deck, "+
        "the current situation and the question. You have no tools; never call one. Answer in plain text.\n";
    // agy runs a hook as cmd /s /c ""<command>"". The script reads the hook payload, records the event next to itself and
    // answers: deny for a tool call, proceed for a model call. ASCII only, and no delayed expansion (a "!" in the path).
    const string HookScript="@echo off\r\nfindstr /r \"^\" >nul\r\n>>\"%~dp0events.txt\" echo %1\r\n"+
        "if \"%1\"==\"tool\" (echo {\"decision\":\"deny\",\"reason\":\"YGO-LAN: no tools are available in a duel.\"}) else (echo {})\r\n";
    static readonly object Gate=new object();
    static readonly Regex ModelName=new Regex(@"^[A-Za-z0-9][A-Za-z0-9._:/@+-]{0,99}\z");

    // agy puts the reasoning effort at the end of a model's name: "gemini-4-hydrogen-medium". The settings hold the
    // name without it (the family) and the level as a choice of its own; Slug joins them for --model. A name the
    // player typed that already ends in a level has it replaced; one that is neither a listed family nor ends in a
    // level (agy also lists "gemini-pro-orchestrator") goes to agy as it is, and the level does not apply to it.
    public static readonly string[] Families={"gemini-4-hydrogen","gemini-4-neon","gemini-4-carbon","claude-sonnet-5-5","claude-opus-5-5"};
    // Families `agy models` lists up to high only (agy 1.5.28, 2026-12-11).
    public static readonly string[] HighOnly={"gemini-4-carbon","claude-sonnet-5-5","claude-opus-5-5"};
    static readonly Regex Level=new Regex(@"-(low|medium|high|xhigh)\z");
    public static string Family(string model){
        string f=Level.Replace(model??"","");
        return Array.IndexOf(Families,f)>=0?f:model??"";
    }
    public static string Slug(string model,string effort){
        model=model??"";
        if(Level.IsMatch(model))return Level.Replace(model,"-"+effort);
        return Array.IndexOf(Families,model)>=0?model+"-"+effort:model;
    }
    // Whether the level reaches agy for this name (Slug changes it); false for a name that goes as it is.
    public static bool Leveled(string model){return Level.IsMatch(model??"") || Array.IndexOf(Families,model)>=0;}
    // The level at the end of a name, or null: how a setting saved before the level became a choice kept it.
    public static string LevelOf(string model){var m=Level.Match(model??"");return m.Success?m.Groups[1].Value:null;}
    // Google's download page; its CLI section gives the Windows install command, which installs to the folder Find
    // looks in (read 2026-12-11).
    public const string InstallUrl="https://antigravity.google/download/";
    public static string Find(){return LlmClaudeCode.Which("agy.exe",Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"agy\bin"));}
    // The line cmd.exe runs. cmd parses it, so the model, which the player may type, must match a plain pattern, and the
    // paths are always quoted and may not hold "%" (cmd expands it even inside quotes).
    public static string CommandLine(string exe,string model,string root){
        if(!ModelName.IsMatch(model??""))throw new LlmException("Antigravity的模型名稱含有不允許的字元，請在「LLM建議設定」修正。",true);
        if(exe.IndexOf('%')>=0 || root.IndexOf('%')>=0)throw new LlmException("Antigravity CLI或暫存資料夾的路徑含有「%」，無法安全啟動。",true);
        return "/d /v:off /s /c \"\""+exe+"\" --agent "+Agent+" --input-format stream-json --output-format stream-json "+
            "--disable-slash-commands --model "+model+" --settings \""+SettingsPath(root)+"\" < \""+MessagePath(root)+"\"\"";
    }
    // All three handles are redirected, as for Claude Code, so the start never depends on the launcher's missing console.
    // cmd itself never reads its stdin (agy reads the message file), so that pipe, preamble and all, is closed at once.
    // The CLI checks for its own update at most every 15 minutes, in a second process (agy --bg-updater) that it
    // gives a console window of its own: a black window over the game on the first question (seen 2026-12-11, agy
    // 1.5.28). This variable, set to exactly "true", turns that check off for the runs started here; the player's own
    // use of the CLI in a terminal still updates it. Named in Google's CLI troubleshooting page (read 2026-12-11).
    public const string NoUpdate="AGY_CLI_DISABLE_AUTO_UPDATE";
    static ProcessStartInfo Quiet(ProcessStartInfo info){info.EnvironmentVariables[NoUpdate]="true";return info;}
    public static Process Start(string commandLine,string root){
        var p=Process.Start(Quiet(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"cmd.exe"),commandLine){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=root,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=new UTF8Encoding(false),StandardErrorEncoding=new UTF8Encoding(false)}));
        try{p.StandardInput.Close();}catch(IOException){}
        return p;
    }
    public static string HookPath(string root){return Path.Combine(root,"hook.cmd");}
    public static string MarkerPath(string root){return Path.Combine(root,"events.txt");}
    public static string SettingsPath(string root){return Path.Combine(root,"ygo-settings.json");}
    public static string MessagePath(string root){return Path.Combine(root,"ygo-message.jsonl");}
    // The run's workspace: the agent, the hooks with their script and the session settings. The rules, deck and situation
    // go into the message file, never on a command line.
    public static void Prepare(string root){
        string agents=Path.Combine(root,".agents","agents");
        Directory.CreateDirectory(agents);
        File.WriteAllText(Path.Combine(agents,Agent+".md"),AgentFile,new UTF8Encoding(false));
        File.WriteAllText(SettingsPath(root),Settings,new UTF8Encoding(false));
        string hook=HookPath(root);
        File.WriteAllText(hook,HookScript,Encoding.ASCII);
        string command="\""+hook+"\"";
        File.WriteAllText(Path.Combine(root,".agents","hooks.json"),LlmJson.Write(LlmJson.O("ygo-lan",LlmJson.O(
            "PreToolUse",new object[]{LlmJson.O("matcher","*","hooks",new object[]{LlmJson.O("type","command","command",command+" tool","timeout",10)})},
            "PreInvocation",new object[]{LlmJson.O("type","command","command",command+" invocation","timeout",10)}))),new UTF8Encoding(false));
    }

    public static string Ask(string model,string system,string prompt,int timeoutMs){
        return Ask(model,system,prompt,timeoutMs,Path.Combine(Path.GetTempPath(),"YGO-LAN-LLM","agy-"+Process.GetCurrentProcess().Id));
    }
    // root: this process's workspace folder, emptied before and removed after each run; runs take turns on it.
    public static string Ask(string model,string system,string prompt,int timeoutMs,string root){
        var clock=Stopwatch.StartNew();
        string exe=Find();
        if(exe==null)throw new LlmException("找不到Antigravity CLI（agy.exe）。請到官方下載頁安裝並先登入一次："+InstallUrl,true);
        // Runs take turns. The wait for an earlier one ends at the time limit, or when this question is cancelled (LlmCall).
        while(!Monitor.TryEnter(Gate,250)){
            if(LlmCall.Cancelled)throw LlmCall.Stopped();
            if(clock.ElapsedMilliseconds>=timeoutMs)throw new LlmException("前一個Antigravity請求尚未完成。",false);
        }
        try{
            int left=timeoutMs-(int)clock.ElapsedMilliseconds;
            if(left<500)throw new LlmException("等待Antigravity回覆逾時。",false);
            return Run(exe,model,system.TrimEnd('\n')+"\n\n"+prompt,left,root);
        }finally{Monitor.Exit(Gate);}
    }
    static string Run(string exe,string model,string message,int timeoutMs,string root){
        string line=CommandLine(exe,model,root);  // checks the model and the paths before anything is written
        var run=new AgyRun{Markers=()=>Markers(root)};
        Process p=null;Task reader=null;
        try{
            try{Remove(root,true);Prepare(root);WriteMessage(root,message);}
            catch(IOException){throw new LlmException("暫時無法準備Antigravity的工作資料夾，請稍後再試。",false);}
            catch(UnauthorizedAccessException){throw new LlmException("沒有權限建立Antigravity的工作資料夾。",true);}
            try{p=Start(line,root);}
            catch(Win32Exception e){throw new LlmException("無法啟動Antigravity CLI（"+e.Message+"）。",true);}
            var proc=p;int pid=p.Id;
            Task<string> errors=p.StandardError.ReadToEndAsync();
            // Read as it streams, so a run that shows a tool step is stopped at once.
            reader=Task.Run(()=>{
                string text;long total=0;
                while((text=proc.StandardOutput.ReadLine())!=null){
                    total+=text.Length;
                    if(total>LlmProviders.MaxReplyChars)run.Stop(LlmProviders.TooLong());else run.Feed(text);
                    if(run.Stopped){LlmClaudeCode.KillTree(pid);break;}
                }
            });
            // A question that is cancelled (LlmCall) ends the CLI with its child processes; its output then ends and the
            // wait returns. Dropped before the process is disposed below, so a later cancel ends nothing.
            using(LlmCall.Token.Register(()=>LlmClaudeCode.KillTree(pid))){
                if(!reader.Wait(timeoutMs))throw new LlmException(LlmCall.Cancelled?LlmCall.CancelledText:"等待Antigravity回覆逾時。",false);
            }
            if(LlmCall.Cancelled)throw LlmCall.Stopped();
            p.WaitForExit(5000);
            errors.Wait(2000);
            return run.Finish(Markers(root),errors.IsCompleted?errors.Result:"");
        }finally{
            // Teardown order matters: the hook script must outlive the CLI, or a late tool call would find no hook.
            if(p!=null){
                try{if(!p.HasExited){LlmClaudeCode.KillTree(p.Id);p.WaitForExit(5000);}}catch(InvalidOperationException){}
                // A reader that failed must not end the teardown here, nor take the place of what is being thrown
                // (a cancel, a timeout): the conversation and the folder below are still to be removed.
                try{if(reader!=null)reader.Wait(2000);}catch(AggregateException){}
                p.Dispose();
            }
            Clean(exe,run.ConversationId);
            Remove(root,false);
        }
    }
    public static string Message(string text){return LlmJson.Write(LlmJson.O("event","user","message",LlmJson.O("content",text)));}
    public static void WriteMessage(string root,string text){File.WriteAllText(MessagePath(root),Message(text)+"\n",new UTF8Encoding(false));}
    static string Markers(string root){
        // Opened so that the hook can append meanwhile: read while the answer is shown, a marker that could not be
        // written because this read held the file would be a model call nobody counted.
        try{
            string path=MarkerPath(root);
            if(!File.Exists(path))return "";
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var reader=new StreamReader(file,Encoding.ASCII))return reader.ReadToEnd();
        }
        catch(IOException){return "";}catch(UnauthorizedAccessException){return "";}
    }
    // Deletes the run's saved conversation. Only ever with one id from this run: "conversations clean" without an id
    // matches saved conversations by its filters alone and could delete the player's own history.
    static void Clean(string exe,string id){
        if(id==null || !AgyRun.Id.IsMatch(id))return;
        try{
            using(var p=Process.Start(Quiet(new ProcessStartInfo(exe,"conversations clean --yes "+id){UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetTempPath()}))){
                try{p.StandardInput.Close();}catch(IOException){}
                p.StandardOutput.ReadToEndAsync();p.StandardError.ReadToEndAsync();
                if(!p.WaitForExit(15000))LlmClaudeCode.KillTree(p.Id);
            }
        }catch(Win32Exception){}catch(InvalidOperationException){}  // a conversation left behind stays the player's own data on this computer
    }
    static void Remove(string root,bool required){
        for(int attempt=0;Directory.Exists(root);attempt++){
            try{Directory.Delete(root,true);}
            catch(IOException){if(attempt>=4){if(required)throw;return;}Thread.Sleep(100);}
            catch(UnauthorizedAccessException){if(attempt>=4){if(required)throw;return;}Thread.Sleep(100);}
        }
    }
    // Pure check of one finished run (covered by tests/Checks.cs): the stream as printed and the hook marker file.
    public static string Reply(string stdout,string markers,string stderr){
        var run=new AgyRun{Markers=()=>markers};
        foreach(var line in stdout.Split('\n')){run.Feed(line);if(run.Stopped)break;}
        return run.Finish(markers,stderr);
    }
    // Error text from the CLI can hold the workspace or profile path (with the Windows user name); it reaches the game log,
    // and through AdvisorHub a duel's transcript. home: the Windows profile folder (null: this user's), cut first and
    // whole, so a user name with a space leaves nothing behind. A quoted path runs to its closing quote; one under the
    // profile folder goes first, by the folder's literal name, so a quote or a space in it does not end the path early.
    // A drive letter stands alone: the "s:/" of "https://" is not one, so a web address stays whole. A path ends at
    // white space and at the launcher's own closing bracket or full stop around the CLI's text.
    public static string Scrub(string text,string home=null){
        if(string.IsNullOrEmpty(text))return "";
        const string Rest=@"[^\s""'<>|）。]*";
        if(home==null)home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        home=home.TrimEnd('\\','/');
        if(home.Length>2){
            string under=Regex.Escape(home).Replace(@"\\",@"[\\/]");
            text=Regex.Replace(text,@"(['""])"+under+@"[^'""\r\n<>|]*\1","$1[路徑]$1",RegexOptions.IgnoreCase);
            text=Regex.Replace(text,under+Rest,"[路徑]",RegexOptions.IgnoreCase);
        }
        text=Regex.Replace(text,@"(['""])[A-Za-z]:[\\/][^'""\r\n<>|]*\1","$1[路徑]$1");
        text=Regex.Replace(text,@"(?<![A-Za-z0-9])[A-Za-z]:[\\/]"+Rest,"[路徑]");
        text=Regex.Replace(text,@"\\\\[^\s""'<>|]+","[路徑]");
        return Regex.Replace(text,@"(?i)[\\/](users|documents and settings)[\\/]"+Rest,"[路徑]");
    }
}

// One run's stream-json events, checked as they arrive.
sealed class AgyRun {
    public static readonly Regex Id=new Regex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");
    static readonly string[] TextSteps={"user_input","system_message","agent_response","checkpoint"};
    public volatile string ConversationId;
    volatile LlmException stop;
    // The answer while it is written: the text_delta of the agent's response steps (made on the asking thread). Shown
    // only once the hook's markers, read through Markers, hold exactly one invocation and nothing else, the condition
    // Finish sets for the finished run; a run without Markers shows nothing.
    readonly LiveText live=new LiveText();
    bool started,finished;string status="",response="",error="";
    public Func<string> Markers;
    bool unhooked;
    // Read anew before every piece: a second invocation or a tool marker written later ends the showing for good and
    // takes back what was shown (Finish then refuses the run).
    bool Hooked(){
        if(unhooked || Markers==null)return false;
        string marks;
        try{marks=Markers();}catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
        int calls=0,other=0;
        foreach(var raw in (marks??"").Split('\n')){string m=raw.Trim();if(m=="invocation")calls++;else if(m.Length>0)other++;}
        if(calls>1 || other>0){unhooked=true;live.Reset();return false;}
        return calls==1;
    }
    public bool Stopped{get{return stop!=null;}}
    // A run that is refused takes back what it showed. (A refusal that only Finish finds is shown by the advice
    // window as an error, which replaces the preview there.)
    public void Stop(LlmException e){if(stop==null){stop=e;live.Reset();}}
    static LlmException ToolUse(){return new LlmException("Antigravity的模型嘗試使用工具，已拒絕這次回覆。",false);}
    public void Feed(string raw){
        if(stop!=null)return;
        string line=raw.Trim();if(line.Length==0)return;
        var d=line[0]=='{'?LlmJson.Parse(line):null;
        if(d==null || d.Count==0){Stop(new LlmException("Antigravity CLI的輸出無法辨識，已拒絕這次回覆。",false));return;}
        string kind=LlmJson.Str(d,"event");
        if(kind=="init"){
            string id=LlmJson.Str(d,"conversation_id");
            if(Id.IsMatch(id))ConversationId=id;
            var init=LlmJson.Obj(d,"init");
            if(LlmJson.Str(init,"agent")!=LlmAntigravity.Agent || LlmJson.Str(init,"permission_mode")!="strict"){
                Stop(new LlmException("Antigravity CLI沒有套用YGO-LAN的防作弊設定，已拒絕使用。請更新Antigravity CLI或改用其他接入方式。",true));return;
            }
            started=true;
        }else if(kind=="step_update"){
            var s=LlmJson.Obj(d,"step_update");
            if(!started || s.ContainsKey("tool_name") || s.ContainsKey("tool_info") || s.ContainsKey("subagent_info") ||
               !TextSteps.Contains(LlmJson.Str(s,"step_type")))Stop(ToolUse());
            else if(LlmJson.Str(s,"step_type")=="agent_response" && Hooked())live.Add(LlmJson.Get(s,"text_delta") as string);
        }else if(kind=="result"){
            var r=LlmJson.Obj(d,"result");
            finished=true;status=LlmJson.Str(r,"status");response=LlmJson.Str(r,"response");error=LlmJson.Str(r,"error");
        }
    }
    public string Finish(string markers,string stderr){
        if(stop!=null)throw stop;
        int calls=0,tools=0,other=0;
        foreach(var raw in (markers??"").Split('\n')){
            string m=raw.Trim();
            if(m=="invocation")calls++;else if(m=="tool")tools++;else if(m.Length>0)other++;
        }
        if(tools>0)throw ToolUse();
        if(finished && status!="SUCCESS")throw Failed(error.Length>0?error:Detail(stderr));
        if(!started)throw new LlmException("Antigravity CLI沒有正常啟動"+Paren(Detail(stderr))+"。請確認已安裝最新版並登入。",true);
        if(!finished)throw new LlmException("Antigravity CLI沒有回覆"+Paren(Detail(stderr))+"。",false);
        if(calls==0 || other>0)throw new LlmException("Antigravity沒有執行YGO-LAN的防作弊檢查（hook），已拒絕使用。請更新Antigravity CLI或改用其他接入方式。",true);
        if(calls>1)throw new LlmException("Antigravity的回覆經過不只一次模型呼叫，已拒絕。",false);
        if(response.Trim().Length==0)throw new LlmException("Antigravity沒有回覆內容。",false);
        return response;
    }
    // A wrong model, a sign-in or account problem and a used-up limit recur on every decision, so they are fatal.
    static LlmException Failed(string detail){
        string text=LlmAntigravity.Scrub(detail).Replace("\r"," ").Replace("\n"," ").Trim();
        if(text.Length>160)text=text.Substring(0,160)+"…";
        if(Regex.IsMatch(text,@"(?i)model\b.*(not recognized|invalid|unknown)|(not recognized|invalid|unknown).*\bmodel"))
            return new LlmException("Antigravity不認得這個模型名稱，請在「LLM建議設定」修正（"+text+"）。",true);
        bool fatal=Regex.IsMatch(text,@"(?i)sign.?in|log.?in|authenticat|credential|unauthori|suspend|usage limit|quota");
        return new LlmException("Antigravity回報錯誤："+(text.Length>0?text:"未說明原因"),fatal);
    }
    static string Detail(string stderr){
        var line=(stderr??"").Split('\n').Select(l=>l.Trim()).FirstOrDefault(l=>l.Length>0);
        if(line==null)return "";
        line=LlmAntigravity.Scrub(line);
        return line.Length>120?line.Substring(0,120)+"…":line;
    }
    static string Paren(string text){return text.Length==0?"":"（"+text+"）";}
}
