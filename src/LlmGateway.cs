using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// LLM routes and the gateway pipe of the advice window (src/LlmAdvisor.cs). The game (client/LlmAdvisor.cs) sends the
// public board over a named pipe that only this Windows user can open; a question the player asks in the advice window
// goes out with the player's own route: an API key kept with DPAPI, the player's own ChatGPT sign-in (LlmChatGpt.cs),
// the player's own logged-in Claude Code with every tool off, or the player's own logged-in Antigravity CLI with its
// tools fenced off (LlmAntigravity.cs). A key goes only to its provider's HTTPS endpoint; it never reaches the game, the
// host or a log. Raw HTTP instead of the providers' SDKs: the launcher is built by the .NET Framework compiler (C# 5)
// with no package restore, and the SDKs need newer runtimes.

sealed class LlmException : Exception {
    // Fatal: a setup problem every later question would hit as well (no route, bad key, tools not off).
    // Refused: the model's safety check stopped this answer, on a route where the same question asked once more is
    // worth a try (the two Claude routes). The advice hub then asks once more by itself (AdvisorHub.Answer).
    public readonly bool Fatal,Refused;
    public LlmException(string message,bool fatal,bool refused=false):base(message){Fatal=fatal;Refused=refused;}
}

delegate string LlmAsk(string system,string prompt,int timeoutMs);

// The question a thread is answering can be given up (the advice window's cancel button, or its conversation closing).
// The switch travels as the asking thread's own value, not as a parameter, so every route sees it without a change to
// LlmAsk: an HTTPS call is aborted, a Claude Code or Antigravity run is ended with its child processes. A thread that
// set none (the settings dialog's connection test) is never cancelled.
static class LlmCall {
    public const string CancelledText="已取消這次提問。";
    [ThreadStatic] static CancellationToken token;
    public static CancellationToken Token{get{return token;}}
    public static bool Cancelled{get{return token.IsCancellationRequested;}}
    // Runs work on this thread with stop as its switch; the switch that was set before comes back afterwards.
    public static T Run<T>(CancellationToken stop,Func<T> work){
        var outer=token;token=stop;
        try{return work();}finally{token=outer;}
    }
    public static LlmException Stopped(){return new LlmException(CancelledText,false);}
    // What a route can tell the asker while and after it answers, carried the same way as the switch: the answer's
    // text so far (a route that streams; "" when what was shown no longer stands) and the tokens the answer took.
    // A route that reports neither needs no change.
    [ThreadStatic] static Action<string> onText;
    [ThreadStatic] static Action<LlmUsage> onUsage;
    public static T Watch<T>(Action<string> text,Action<LlmUsage> usage,Func<T> work){
        var outerText=onText;var outerUsage=onUsage;onText=text;onUsage=usage;
        try{return work();}finally{onText=outerText;onUsage=outerUsage;}
    }
    public static void Text(string soFar){var f=onText;if(f!=null)f(soFar);}
    // The asking thread's text callback, for a route whose output is read on another thread (the two CLI routes).
    public static Action<string> TextSink{get{return onText;}}
    public static void Usage(LlmUsage usage){var f=onUsage;if(f!=null)f(usage);}
}
// Tokens of one answer as the service counted them. Input is everything sent (cached parts included); CacheRead is
// the part of it read from the service's cache; Output includes the model's thinking.
sealed class LlmUsage {public long Input,CacheRead,Output;}
// The text of an answer while a route reads it piece by piece: reported to the asker at most every
// LlmProviders.TextEveryMs. Made on the asking thread; Add and Reset may then run on the thread that reads the output.
sealed class LiveText {
    readonly StringBuilder text=new StringBuilder();
    readonly System.Diagnostics.Stopwatch since=System.Diagnostics.Stopwatch.StartNew();
    readonly Action<string> sink=LlmCall.TextSink;
    bool shown;
    public void Add(string piece){
        if(sink==null || string.IsNullOrEmpty(piece) || text.Length+piece.Length>LlmProviders.MaxReplyChars)return;
        text.Append(piece);
        if(!shown || since.ElapsedMilliseconds>=LlmProviders.TextEveryMs){shown=true;since.Restart();sink(text.ToString());}
    }
    // What was shown no longer stands (the service started the answer over).
    public void Reset(){text.Clear();if(shown && sink!=null)sink("");shown=false;}
}

sealed class LlmRoute {
    public string Id,Name,Note,DefaultModel; public string[] Models; public bool NeedsKey;
    // The thinking levels the player can choose on this route, the default first; null where the route has no choice.
    public string[] Efforts;
    // A route that runs a program installed on this computer: its name as shown to the player, how the launcher
    // finds it (null when it is not installed) and the vendor's own install page, which the settings dialog links to
    // and the error of a question names when the program is missing. Null on the other routes.
    public string Cli,InstallUrl; public Func<string> Locate;
    public override string ToString(){return Name;}
}

static class LlmRoutes {
    // The thinking levels of the three API key routes, the default first (the player's decision, 2026-12-11: medium,
    // high and xhigh as on the Claude subscription route, without its max, and never a fast mode). Declared above All,
    // which uses it.
    public const string DefaultApiEffort="medium";
    public static readonly string[] ApiEfforts={DefaultApiEffort,"high","xhigh"};
    public static string ApiEffort(string effort){return Array.IndexOf(ApiEfforts,effort)>=0?effort:DefaultApiEffort;}
    // Model ids from the providers' docs and model pages, read 2026-12-08. The dialog's model box stays editable.
    public static readonly LlmRoute[] All={
        new LlmRoute{Id="anthropic",Name="Claude API（API key）",NeedsKey=true,DefaultModel="claude-opus-5-5",
            Models=new[]{"claude-opus-5-5","claude-sonnet-5-5","claude-haiku-5-5"},Efforts=ApiEfforts,
            Note="以你自己的Anthropic API key呼叫Claude API，費用由你的帳號支付。預設claude-opus-5-5；claude-haiku-5-5較快。"},
        new LlmRoute{Id="openai",Name="OpenAI API（API key）",NeedsKey=true,DefaultModel="gpt-6.2-astra",
            Models=new[]{"gpt-6.2-astra","gpt-6.2-sol","gpt-6.1-terra","gpt-6-luna"},Efforts=ApiEfforts,
            Note="以你自己的OpenAI API key呼叫Responses API，費用由你的帳號支付。"},
        // Default from the SIWC inference guide's example request; the list is replaced by the account's own catalog
        // (GET /v1/models) once signed in.
        new LlmRoute{Id=LlmChatGpt.Route,Name="ChatGPT方案（Sign in with ChatGPT）",NeedsKey=false,DefaultModel="gpt-6.2-sol",
            Models=new[]{"gpt-6.2-sol","gpt-6.2-astra","gpt-6.1-terra","gpt-6-luna"},Efforts=ApiEfforts,
            Note="以你自己的ChatGPT帳號登入（Sign in with ChatGPT），LLM建議的請求使用你的ChatGPT方案額度，YGO-LAN不另外收費。登入資訊以Windows帳戶加密存在這台電腦，不會送往主機。"},
        new LlmRoute{Id="gemini",Name="Gemini API（API key）",NeedsKey=true,DefaultModel="gemini-4-hydrogen",
            Models=new[]{"gemini-4-hydrogen","gemini-4-carbon","gemini-4-neon","gemini-3.8-flash"},Efforts=ApiEfforts,
            Note="以你自己的Gemini API key呼叫Interactions API，費用由你的帳號支付。"},
        new LlmRoute{Id="claude-code",Name="Claude訂閱（本機Claude Code）",NeedsKey=false,DefaultModel="claude-opus-5-5",
            Models=new[]{"claude-opus-5-5","claude-sonnet-5-5","claude-haiku-5-5"},Efforts=LlmClaudeCode.Efforts,
            Cli="Claude Code（claude.exe）",InstallUrl=LlmClaudeCode.InstallUrl,Locate=LlmClaudeCode.Find,
            Note="使用這台電腦上你已登入的Claude Code（claude.exe），所有工具皆停用；啟動器不讀取也不保存其登入資訊。每次提問另需約2秒啟動時間。"},
        // Model families from `agy models` (agy 1.5.28, 2026-12-11). agy names a model with its reasoning effort at the
        // end ("gemini-4-hydrogen-medium"); the list holds the names without it and LlmAntigravity.Slug adds the chosen
        // level.
        new LlmRoute{Id=LlmAntigravity.Route,Name="Antigravity方案（本機Antigravity CLI）",NeedsKey=false,DefaultModel="gemini-4-hydrogen",
            Models=LlmAntigravity.Families,Efforts=ApiEfforts,
            Cli="Antigravity CLI（agy.exe）",InstallUrl=LlmAntigravity.InstallUrl,Locate=LlmAntigravity.Find,
            Note="使用這台電腦上你已登入的Antigravity CLI（agy.exe），工具由權限規則與hook封鎖並逐次檢查；啟動器不讀取其登入資訊。每次提問另需數秒啟動時間。"},
    };
    public static LlmRoute Find(string id){return All.FirstOrDefault(r=>r.Id==id);}
    // "Claude API · claude-opus-5-5": the saved route's name without the note in brackets, then its model, then the
    // thinking level where the route offers a choice; "" while no route is set.
    public static string Label(LlmSettings settings){
        var r=Find(settings.Route);
        if(r==null)return "";
        int cut=r.Name.IndexOf('（');
        string label=(cut>0?r.Name.Substring(0,cut):r.Name)+" · "+settings.Model(r.Id);
        return LevelApplies(r,settings.Model(r.Id))?label+" · 思考程度"+settings.Effort(r.Id):label;
    }
    // False where the route has no choice of level, or the model is an Antigravity name the level is not added to
    // (LlmAntigravity.Slug): the settings dialog and the label then show no level.
    public static bool LevelApplies(LlmRoute r,string model){
        return r!=null && r.Efforts!=null && (r.Id!=LlmAntigravity.Route || LlmAntigravity.Leveled(model));
    }
}

// Route, models, thinking levels, DPAPI-protected keys and the transcript folder in %LOCALAPPDATA%\YGO-LAN\llm.json.
// Only this Windows user can decrypt a key.
sealed class LlmSettings {
    static readonly byte[] Entropy=Encoding.UTF8.GetBytes("YGO-LAN LLM gateway key v1");
    readonly string path;
    readonly Dictionary<string,string> models=new Dictionary<string,string>(), keys=new Dictionary<string,string>(),
        efforts=new Dictionary<string,string>();
    public string Route="";
    // Where each duel's advice conversation is saved when the duel ends; "" deletes it instead.
    public string Transcripts="";
    // The file was there but did not hold settings; what Load returned is the empty start, not the player's choice.
    public bool Damaged;
    public LlmSettings(string profile){path=Path.Combine(profile,"llm.json");}
    // The transcript folder for a duel that is closing. A damaged file throws like an unreadable one, so the hub keeps
    // the folder it last read instead of taking the empty start for "do not save" and deleting the conversation.
    public static string TranscriptFolder(string profile){
        var s=Load(profile);
        if(s.Damaged)throw new InvalidDataException();
        return s.Transcripts;
    }
    public string FilePath{get{return path;}}
    public static LlmSettings Load(string profile){
        var s=new LlmSettings(profile);
        // Only a file that is not there starts empty. One that cannot be reached (no access, in use) throws: File.Exists
        // says false for it too, and the empty start would read as "keep no transcript" when a duel closes.
        string text;
        try{text=File.ReadAllText(s.path,Encoding.UTF8);}
        catch(FileNotFoundException){return s;}catch(DirectoryNotFoundException){return s;}
        try{
            var data=new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string,object>;
            if(data==null)s.Damaged=true;
            else{
                s.Route=LlmJson.Str(data,"route");s.Transcripts=LlmJson.Str(data,"transcripts");
                foreach(var e in LlmJson.Obj(data,"models"))if(e.Value is string)s.models[e.Key]=(string)e.Value;
                foreach(var e in LlmJson.Obj(data,"keys"))if(e.Value is string)s.keys[e.Key]=(string)e.Value;
                foreach(var e in LlmJson.Obj(data,"efforts"))if(e.Value is string)s.efforts[e.Key]=(string)e.Value;
            }
        }catch(ArgumentException){s.Damaged=true;}catch(InvalidOperationException){s.Damaged=true;}  // unreadable settings start empty; the player re-enters them
        return s;
    }
    public void Save(){
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var data=new Dictionary<string,object>{{"route",Route},{"models",models},{"keys",keys},{"efforts",efforts},{"transcripts",Transcripts}};
        // A temporary file of its own, so two saves at once cannot write into each other's. The launcher runs once per
        // Windows session and its settings dialog is modal, so a second writer is rare: a launcher of this user in
        // another Windows session, or the test host. The save that lands last then stands as a whole.
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            File.WriteAllText(temp,new JavaScriptSerializer().Serialize(data),new UTF8Encoding(false));
            if(File.Exists(path))File.Replace(temp,path,null);else File.Move(temp,path);
        }finally{try{File.Delete(temp);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    public string Model(string route){
        // An Antigravity model saved before the level became a choice ("gemini-4-hydrogen-low") is shown as its family.
        string m;if(models.TryGetValue(route,out m) && m.Length>0)return route==LlmAntigravity.Route?LlmAntigravity.Family(m):m;
        var r=LlmRoutes.Find(route);return r==null?"":r.DefaultModel;
    }
    public void SetModel(string route,string model){models[route]=model.Trim();}
    // The thinking level for a route that offers a choice: the saved level when the route still offers it, else the
    // route's default (a hand-edited or outdated value never reaches the model); "" for a route without the choice.
    public string Effort(string route){
        var r=LlmRoutes.Find(route);
        if(r==null || r.Efforts==null)return "";
        string e;if(efforts.TryGetValue(route,out e) && Array.IndexOf(r.Efforts,e)>=0)return e;
        // An Antigravity setting saved before the level became a choice has it at the end of the model name: a level
        // still offered is kept ("gemini-4-hydrogen-high" stays high), the old low becomes the default.
        string m;
        if(route==LlmAntigravity.Route && !efforts.ContainsKey(route) && models.TryGetValue(route,out m) &&
           Array.IndexOf(r.Efforts,LlmAntigravity.LevelOf(m))>=0)return LlmAntigravity.LevelOf(m);
        return r.Efforts[0];
    }
    public void SetEffort(string route,string effort){efforts[route]=effort;}
    public bool HasKey(string route){return keys.ContainsKey(route);}
    public string Key(string route){
        string blob;if(!keys.TryGetValue(route,out blob))return null;
        try{return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(blob),Entropy,DataProtectionScope.CurrentUser));}
        catch(CryptographicException){return null;}catch(FormatException){return null;}
    }
    public void SetKey(string route,string key){
        if(string.IsNullOrEmpty(key)){keys.Remove(route);return;}
        keys[route]=Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key),Entropy,DataProtectionScope.CurrentUser));
    }
    // Deletes the route's saved key from the file; if the file cannot be written, the key stays in memory too, so the
    // dialog still shows it as saved.
    public void RemoveKey(string route){
        string blob;if(!keys.TryGetValue(route,out blob))return;
        keys.Remove(route);
        try{Save();}catch{keys[route]=blob;throw;}
    }
    // Applies change and writes the file as one step. When either fails (a key that cannot be encrypted, a file that
    // cannot be written), memory goes back to what it was, so a dialog left open after the error still holds what is
    // on disk.
    public void Change(Action<LlmSettings> change){
        string route=Route,transcripts=Transcripts;
        var now=new[]{models,keys,efforts};
        var before=now.Select(d=>new Dictionary<string,string>(d)).ToArray();
        try{change(this);Save();}
        catch{
            Route=route;Transcripts=transcripts;
            for(int i=0;i<now.Length;i++){now[i].Clear();foreach(var e in before[i])now[i][e.Key]=e.Value;}
            throw;
        }
    }
}

// Named pipe server. One message per connection from the game: {"type":"advisor-snapshot",...} or
// {"type":"advisor-event",...}, answered with {"ok":true} or {"ok":false,"error"}. Nothing that arrives here reaches a
// model by itself; the launcher asks only when the player sends a question. The pipe's DACL admits only this Windows
// user (network logons are denied outright), and one instance always stays open so another account cannot take over
// the name.
sealed class LlmGateway : IDisposable {
    public const int MaxRequestBytes=1<<20;
    public static readonly string[] Events={"begin","end","toggle"};
    public static string PipeName{get{return "YGO-LAN-LLM-"+WindowsIdentity.GetCurrent().User.Value;}}
    readonly string pipe;
    readonly IAdvisorSink sink;
    readonly Thread listener;
    volatile bool done;
    volatile string problem;
    public string Problem{get{return problem;}}
    public LlmGateway(string pipe,IAdvisorSink sink){
        this.pipe=pipe;this.sink=sink;
        if(Exists(pipe)){problem="LLM建議的管道已被其他程式占用，遊戲暫時無法把局面送到建議視窗。";return;}
        listener=new Thread(Listen){IsBackground=true,Name="LLM gateway"};listener.Start();
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool WaitNamedPipe(string name,int timeout);
    static bool Exists(string name){return WaitNamedPipe(@"\\.\pipe\"+name,1) || Marshal.GetLastWin32Error()!=2;}
    public static PipeSecurity Security(){
        var security=new PipeSecurity();
        security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,
            PipeAccessRights.ReadWrite|PipeAccessRights.Synchronize|PipeAccessRights.CreateNewInstance,AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),PipeAccessRights.FullControl,AccessControlType.Deny));
        return security;
    }
    NamedPipeServerStream Create(){
        return new NamedPipeServerStream(pipe,PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,PipeOptions.None,65536,65536,Security());
    }
    void Listen(){
        NamedPipeServerStream waiting=null;
        try{
            waiting=Create();
            while(!done){
                try{waiting.WaitForConnection();}
                catch(IOException){var broken=waiting;waiting=Create();broken.Dispose();continue;}  // the client left before it was accepted
                if(done)break;
                // A fresh instance listens before the connected one can close, so the name never lapses.
                var connected=waiting;waiting=null;
                long ticket=accepted++;
                try{waiting=Create();}
                finally{new Thread(()=>Serve(connected,ticket)){IsBackground=true,Name="LLM request"}.Start();}
            }
        }catch(Exception e){if(!done)problem="無法開啟LLM建議的管道（"+e.GetType().Name+"）。";}
        finally{if(waiting!=null)waiting.Dispose();}
    }
    void Serve(NamedPipeServerStream server,long ticket){
        using(server){
            try{
                string line=null,answer;
                // Also when the read fails: the turn has to pass to the connections accepted after this one.
                try{line=ReadLine(server);}
                finally{answer=InTurn(ticket,line);}
                if(answer==null)return;
                var reply=Encoding.UTF8.GetBytes(answer+"\n");
                server.Write(reply,0,reply.Length);server.Flush();server.WaitForPipeDrain();
            }catch(IOException){}catch(ObjectDisposedException){}
        }
    }
    // How long a message waits for the connections accepted before it; shorter than the game's own wait for an answer.
    internal int TurnMs=2000;
    readonly object order=new object();
    long accepted,turn;
    // Handles line (null: the connection sent none) once every connection accepted earlier has had its turn, and gives
    // the answer. The game sends one message at a time, so the order of acceptance is the order it sent them. A second
    // connection of the same game overlaps the first only after the game stopped waiting for an answer; served as they
    // come, its end event could then reach the advice window before the board sent ahead of it. A connection still
    // without its line after TurnMs is passed over, so one that never sends a line holds nobody up. A line it sends
    // after that is refused: handled then, it would come behind the messages sent after it, and a board of the previous
    // duel would close the next duel's conversation (AdvisorHub.Follow). The game holds one connection at a time, so
    // none of its messages is ever passed over.
    string InTurn(long ticket,string line){
        lock(order){
            var waited=Stopwatch.StartNew();
            int left;
            while(turn<ticket && (left=TurnMs-(int)waited.ElapsedMilliseconds)>0)Monitor.Wait(order,left);
            if(turn>ticket)return line==null?null:Refuse("這則訊息晚於之後的訊息送達，未處理。");
            // Handled inside the lock: a connection that gives up its wait meanwhile cannot hand its own message to the
            // sink first. Handle only posts to the advice window's thread, so the lock is held briefly.
            turn=ticket+1;
            try{return line==null?null:Handle(line);}
            finally{Monitor.PulseAll(order);}
        }
    }
    // One request line; "" when it runs past MaxRequestBytes, the chunk holding its end included.
    internal static string ReadLine(Stream s){
        var bytes=new MemoryStream();var chunk=new byte[8192];
        while(true){
            int n=s.Read(chunk,0,chunk.Length);if(n<=0)break;
            int end=Array.IndexOf(chunk,(byte)'\n',0,n);
            bytes.Write(chunk,0,end<0?n:end);
            if(bytes.Length>MaxRequestBytes)return "";
            if(end>=0)break;
        }
        return bytes.Length==0?null:Encoding.UTF8.GetString(bytes.ToArray());
    }
    public string Handle(string line){
        try{
            Dictionary<string,object> m=null;
            try{m=new JavaScriptSerializer{MaxJsonLength=MaxRequestBytes*2}.DeserializeObject(line) as Dictionary<string,object>;}
            catch(ArgumentException){}catch(InvalidOperationException){}
            string type=LlmJson.Str(m,"type");
            if(type=="advisor-snapshot"){
                var snapshot=AdvisorSnapshot.From(m);
                if(snapshot==null)return Refuse("局面資料格式不正確。");
                sink.Snapshot(snapshot);
            }else if(type=="advisor-event"){
                object pid=LlmJson.Get(m,"pid");string duel=LlmJson.Get(m,"duel") as string,name=LlmJson.Str(m,"event");
                if(!(pid is int) || (int)pid<=0 || !AdvisorSnapshot.ValidDuel(duel) || Array.IndexOf(Events,name)<0)return Refuse("事件格式不正確。");
                sink.Event((int)pid,duel,name);
            }else return Refuse("不支援的訊息。");
            return LlmJson.Write(new Dictionary<string,object>{{"ok",true}});
        }catch(Exception e){
            return Refuse("LLM建議的管道發生錯誤（"+e.GetType().Name+"）。");
        }
    }
    static string Refuse(string error){return LlmJson.Write(new Dictionary<string,object>{{"ok",false},{"error",error}});}
    public void Dispose(){
        if(done)return;done=true;
        if(listener==null)return;
        // A throwaway connection wakes the listener blocked in WaitForConnection.
        try{using(var wake=new NamedPipeClientStream(".",pipe,PipeDirection.InOut)){wake.Connect(500);}}catch(Exception){}
    }
}

static class LlmJson {
    public static object Get(Dictionary<string,object> d,string key){object v;return d!=null && d.TryGetValue(key,out v)?v:null;}
    public static string Str(Dictionary<string,object> d,string key){return Get(d,key) as string??"";}
    public static Dictionary<string,object> Obj(Dictionary<string,object> d,string key){return Get(d,key) as Dictionary<string,object>??new Dictionary<string,object>();}
    public static IEnumerable<Dictionary<string,object>> Items(Dictionary<string,object> d,string key){
        var list=Get(d,key) as IEnumerable;
        return list==null || list is string?Enumerable.Empty<Dictionary<string,object>>():list.OfType<Dictionary<string,object>>();
    }
    public static int Count(Dictionary<string,object> d,string key){var list=Get(d,key) as ICollection;return list==null?-1:list.Count;}
    public static Dictionary<string,object> Parse(string json){
        try{return new JavaScriptSerializer{MaxJsonLength=int.MaxValue}.DeserializeObject(json) as Dictionary<string,object>??new Dictionary<string,object>();}
        catch(ArgumentException){return new Dictionary<string,object>();}catch(InvalidOperationException){return new Dictionary<string,object>();}
    }
    public static string Write(object value){return new JavaScriptSerializer{MaxJsonLength=int.MaxValue}.Serialize(value);}
    public static Dictionary<string,object> O(params object[] pairs){
        var d=new Dictionary<string,object>();for(int i=0;i+1<pairs.Length;i+=2)d[(string)pairs[i]]=pairs[i+1];return d;
    }
}

// The provider calls. Each has a pure body builder and reply parser (covered by tests/Checks.cs) around one HTTPS POST.
static class LlmProviders {
    public const string AnthropicVersion="2026-10-21", AnthropicFallbackBeta="server-side-fallback-2026-07-01";
    public static bool ValidModel(string model){return model!=null && Regex.IsMatch(model,@"^[A-Za-z0-9._:-]{1,80}$");}
    public static bool ValidKey(string key){return key!=null && Regex.IsMatch(key,@"^[\x21-\x7E]{8,512}$");}
    public static LlmAsk For(LlmSettings settings){
        var route=LlmRoutes.Find(settings.Route);
        if(route==null)throw new LlmException("尚未設定LLM建議。請在YGO-LAN啟動器按「LLM建議設定」選擇接入方式。",true);
        return For(route.Id,settings.Model(route.Id),route.NeedsKey?settings.Key(route.Id):null,Path.GetDirectoryName(settings.FilePath),
            settings.Effort(route.Id));
    }
    // profile: the folder holding llm.json and chatgpt.json, needed only by the ChatGPT route. effort: the thinking level
    // on a route that offers a choice (LlmRoute.Efforts); fixed into the answerer, so it holds for the whole duel.
    // account: on the ChatGPT route, the account to answer with; null for the one in use (the settings dialog's test).
    public static LlmAsk For(string route,string model,string key,string profile=null,string effort=null,string account=null){
        if(!ValidModel(model))throw new LlmException("模型名稱格式不正確，請在「LLM建議設定」修正。",true);
        if(route=="claude-code"){
            string level=LlmClaudeCode.Effort(effort);
            return (system,prompt,timeout)=>LlmClaudeCode.Ask(model,level,system,prompt,timeout);
        }
        string apiLevel=LlmRoutes.ApiEffort(effort),unsupported=EffortProblem(route,model,apiLevel);
        if(unsupported!=null)throw new LlmException(unsupported,true);
        if(route==LlmAntigravity.Route){
            string slug=LlmAntigravity.Slug(model,apiLevel);
            return (system,prompt,timeout)=>LlmAntigravity.Ask(slug,system,prompt,timeout);
        }
        if(route==LlmChatGpt.Route){
            if(string.IsNullOrEmpty(profile))throw new LlmException("找不到ChatGPT登入資料的位置。",true);
            return (system,prompt,timeout)=>LlmChatGpt.Ask(profile,model,system,prompt,timeout,account,apiLevel);
        }
        if(!ValidKey(key))throw new LlmException("尚未儲存可用的API key，請在「LLM建議設定」輸入。",true);
        if(route=="anthropic")return Scrubbed(key,(system,prompt,timeout)=>AnthropicReply(Send("POST","https://api.anthropic.com/v1/messages",AnthropicHeaders(key,model),"application/json","text/event-stream",AnthropicBody(model,system,prompt,apiLevel),timeout,ReadAnthropic,true),key));
        if(route=="openai")return Scrubbed(key,(system,prompt,timeout)=>OpenAIStreamReply(Send("POST","https://api.openai.com/v1/responses",
            new Dictionary<string,string>{{"Authorization","Bearer "+key}},"application/json","text/event-stream",OpenAIBody(model,system,prompt,apiLevel),timeout,LlmChatGpt.ReadEvents,true),key));
        if(route=="gemini")return Scrubbed(key,(system,prompt,timeout)=>GeminiReply(Send("POST","https://generativelanguage.googleapis.com/v1beta/interactions",
            new Dictionary<string,string>{{"x-goog-api-key",key}},"application/json","text/event-stream",GeminiBody(model,system,prompt,apiLevel),timeout,ReadGemini,true),key));
        throw new LlmException("不支援的接入方式。",true);
    }
    // The Gemini models whose thinking stops at high; xhigh exists on gemini-4-hydrogen and gemini-4-neon (Interactions
    // API docs, read 2026-12-11). What the API answers to xhigh on the others is not documented, so the launcher turns
    // the pair down itself, when the settings are saved or tested and when a duel starts. A model id the player typed
    // that is not listed here goes to the API as it is. Null: nothing known against the pair.
    static readonly string[] GeminiHighOnly={"gemini-4-carbon","gemini-4-argon","gemini-3.8-flash"};
    public static string EffortProblem(string route,string model,string effort){
        if(route=="gemini" && effort=="xhigh" && Array.IndexOf(GeminiHighOnly,model)>=0)
            return model+"的思考程度最高是high。請在「LLM建議設定」改選high，或改用gemini-4-hydrogen、gemini-4-neon。";
        // Antigravity: `agy models` lists no xhigh for these families (agy 1.5.28, 2026-12-11).
        if(route==LlmAntigravity.Route && effort=="xhigh" && Array.IndexOf(LlmAntigravity.HighOnly,LlmAntigravity.Family(model))>=0)
            return LlmAntigravity.Family(model)+"在Antigravity的思考程度最高是high。請在「LLM建議設定」改選high，或改用gemini-4-hydrogen、gemini-4-neon。";
        return null;
    }
    // Error text is shown in the advice window and may be kept in a transcript; a key a provider echoes back (whole or
    // masked) is cut out.
    public static LlmAsk Scrubbed(string key,LlmAsk ask){
        return (system,prompt,timeout)=>{
            try{return ask(system,prompt,timeout);}
            catch(LlmException e){
                string clean=Scrub(e.Message,key);
                if(clean==e.Message)throw;
                throw new LlmException(clean,e.Fatal,e.Refused);
            }
        };
    }
    static string Scrub(string text,string key){
        if(!string.IsNullOrEmpty(key))text=text.Replace(key,"[API key]");
        return Regex.Replace(text,@"(sk-|AIza)\S*","[API key]");
    }

    // What the player reads when a model's safety check stopped an answer: it says that nothing is wrong with the
    // setup, since an ordinary question about a duel is stopped now and then. The category is the service's own word
    // for the kind of stop (Anthropic: reasoning_extraction, cyber...; OpenAI and Gemini: an error code), shown only
    // when it is a plain identifier.
    public static string RefusalText(string service,string category){
        bool plain=Regex.IsMatch(category??"",@"^[A-Za-z0-9_ -]{1,40}$");
        return service+"的安全機制中止了這次回覆"+(plain?"（類別："+category+"）":"")+"。設定沒有問題，一般的提問偶爾也會被中止。";
    }
    // The model itself declined in place of an answer (OpenAI: a refusal part); its own words follow, shortened.
    public static string DeclinedText(string service,string words){
        words=Regex.Replace(words??"",@"\s+"," ").Trim();
        return service+"的模型沒有回答這個問題"+(words.Length==0?"":"，它的說明："+(words.Length>200?words.Substring(0,200)+"…":words))+"。設定沒有問題。";
    }
    // Where the launcher does not ask again by itself: the services say to change the input before another try.
    public const string Rephrase="可以換個問法再問一次。";
    // OpenAI's codes for a request its policy checks turned down (Responses API and the ChatGPT route alike); final for
    // that input, and under some HTTP statuses they would otherwise read as a problem with the key or the sign-in.
    public static bool OpenAIPolicyCode(string code){
        return code=="invalid_prompt" || code=="bio_policy" || code=="misalignment_policy_violation";
    }
    // The first refusal part of a Responses API response object, or null: the model's own words for declining.
    public static string RefusalPart(Dictionary<string,object> response){
        return LlmJson.Items(response,"output").Where(o=>LlmJson.Str(o,"type")=="message")
            .SelectMany(o=>LlmJson.Items(o,"content")).Where(c=>LlmJson.Str(c,"type")=="refusal").Select(c=>LlmJson.Str(c,"refusal")).FirstOrDefault();
    }

    // Anthropic Messages API. The system block (rules, deck list, card texts) is identical for a whole duel, so it is
    // cached. The thinking level is output_config.effort (medium, high or xhigh; the offered models take all three),
    // with no thinking field. No sampling knobs. The request never carries speed: fast mode is asked for per request by
    // that field, so leaving it out keeps the standard speed (the player's decision, 2026-12-11; docs read that day).
    // Server-side fallback exists for Claude Opus 5 / 5.5, the Fable 5 family and Sonnet 5.5; not for Haiku 5.5.
    // The reply is streamed (stream: true; streaming page of the API docs, read 2026-12-11): a long answer is not one
    // silent wait that a network device may cut, and the advice window shows the text as it is written. ReadAnthropic
    // folds the events back into the shape of an unstreamed reply, which AnthropicReply reads as before.
    static bool AnthropicFallback(string model){
        return model.StartsWith("claude-opus-5",StringComparison.Ordinal) || model.StartsWith("claude-fable-5",StringComparison.Ordinal) || model=="claude-sonnet-5-5";
    }
    public static Dictionary<string,string> AnthropicHeaders(string key,string model){
        var h=new Dictionary<string,string>{{"x-api-key",key},{"anthropic-version",AnthropicVersion}};
        if(AnthropicFallback(model))h["anthropic-beta"]=AnthropicFallbackBeta;
        return h;
    }
    public const int MaxOutputTokens=128000;
    public static string AnthropicBody(string model,string system,string prompt,string effort=LlmRoutes.DefaultApiEffort){
        // max_tokens is required here (Messages API reference, read 2026-12-09); the player asked for no limit, so it is the
        // output maximum of the offered models (128K for Opus 5.5, Sonnet 5.5 and Haiku 5.5; the claude-api models table,
        // 2026-12-09). A typed model with a smaller maximum gets the API's error.
        var body=LlmJson.O("model",model,"max_tokens",MaxOutputTokens,
            "system",new object[]{LlmJson.O("type","text","text",system,"cache_control",LlmJson.O("type","ephemeral"))},
            "messages",new object[]{LlmJson.O("role","user","content",prompt)},
            "output_config",LlmJson.O("effort",effort),"stream",true);
        // On a policy decline the API re-runs the request on a fallback model it picks (the "default" form).
        if(AnthropicFallback(model))body["fallbacks"]="default";
        return LlmJson.Write(body);
    }
    public static long Number(Dictionary<string,object> d,string key){
        object v=LlmJson.Get(d,key);
        try{return v==null || v is string?0:Convert.ToInt64(v);}catch(InvalidCastException){return 0;}catch(OverflowException){return 0;}catch(FormatException){return 0;}
    }
    // The event stream of one answer, read up to its message_stop (or an error event), as the JSON an unstreamed reply
    // would be: the text of the text blocks, stop_reason, stop_details and usage. Thinking is not part of the answer.
    // A reply that is no event stream (an HTTP error's JSON body) is returned as it came. While it reads, the text so
    // far goes to LlmCall.Text, at most every TextEveryMs. A "fallback" block marks the point where the service moved
    // the request to another model after a decline: that model carries on from the text already sent, which stays
    // ("nothing you have already received is invalidated", refusals-and-fallback page of the API docs, read 2026-12-11).
    public const int TextEveryMs=300;
    // The reader's own error type: the stream ended before its last event, or held an event that cannot be read.
    public const string StreamBroken="stream_broken";
    public static string ReadAnthropic(TextReader reader){
        var text=new StringBuilder();var data=new StringBuilder();var line=new StringBuilder();var raw=new StringBuilder();
        var usage=new Dictionary<string,object>();
        string stop="";object details=null;Dictionary<string,object> error=null;
        bool events=false,plain=false,done=false,cr=false,shown=false;
        var since=Stopwatch.StartNew();
        Action<string> take=one=>{
            if(plain){raw.Append(one).Append('\n');return;}
            if(!events){
                if(one.Trim().Length==0)return;
                if(one.TrimStart().StartsWith("{",StringComparison.Ordinal)){plain=true;raw.Append(one).Append('\n');return;}
                events=true;
            }
            if(one.StartsWith("data:",StringComparison.Ordinal)){
                if(data.Length+one.Length>MaxReplyChars)throw TooLong();
                data.Append(one.Substring(5).TrimStart(' ')).Append('\n');return;
            }
            if(one.Length>0 || data.Length==0)return;
            var e=LlmJson.Parse(data.ToString());data.Clear();
            string type=LlmJson.Str(e,"type");
            // An event that cannot be read may have carried text: the answer would be missing a piece, so it ends here.
            if(type.Length==0){error=LlmJson.O("type",StreamBroken,"message","");done=true;return;}
            if(type=="message_start"){foreach(var u in LlmJson.Obj(LlmJson.Obj(e,"message"),"usage"))usage[u.Key]=u.Value;}
            else if(type=="content_block_start" || type=="content_block_delta"){
                // A text block may open with text of its own; the deltas add to it. A piece that is not text ends
                // the answer as unreadable: it would be missing from it.
                var part=LlmJson.Obj(e,type=="content_block_start"?"content_block":"delta");
                if(LlmJson.Str(part,"type").Length==0){error=LlmJson.O("type",StreamBroken,"message","");done=true;return;}
                if(LlmJson.Str(part,"type")!=(type=="content_block_start"?"text":"text_delta"))return;
                object piece=LlmJson.Get(part,"text");
                if(!(piece is string)){error=LlmJson.O("type",StreamBroken,"message","");done=true;return;}
                if(((string)piece).Length==0)return;
                text.Append((string)piece);
                if(text.Length>MaxReplyChars)throw TooLong();
                if(!shown || since.ElapsedMilliseconds>=TextEveryMs){shown=true;since.Restart();LlmCall.Text(text.ToString());}
            }
            else if(type=="message_delta"){
                var delta=LlmJson.Obj(e,"delta");
                if(LlmJson.Str(delta,"stop_reason").Length>0){stop=LlmJson.Str(delta,"stop_reason");details=LlmJson.Get(delta,"stop_details");}
                foreach(var u in LlmJson.Obj(e,"usage"))if(u.Value!=null)usage[u.Key]=u.Value;
            }
            // The end without a reason for it is no end to trust: the text may be short of what was written.
            else if(type=="message_stop"){if(stop.Length==0)error=LlmJson.O("type",StreamBroken,"message","");done=true;}
            else if(type=="error"){error=LlmJson.Obj(e,"error");done=true;}
        };
        var buffer=new char[8192];int n;long total=0;
        while(!done && (n=reader.Read(buffer,0,buffer.Length))>0){
            total+=n;
            if(plain && total>MaxReplyChars)throw TooLong();
            for(int i=0;i<n && !done;i++){
                char c=buffer[i];
                if(c=='\n' && cr){cr=false;continue;}
                cr=c=='\r';
                if(c!='\r' && c!='\n'){line.Append(c);if(line.Length>MaxReplyChars)throw TooLong();continue;}
                take(line.ToString());line.Clear();
            }
        }
        // What was left without a line end: the whole of a one-line JSON body, or the last line of a cut stream.
        if(!done && line.Length>0){take(line.ToString());if(!plain && !done)take("");}
        if(plain)return raw.ToString();
        if(error!=null)return LlmJson.Write(LlmJson.O("type","error","error",error));
        if(!done)return LlmJson.Write(LlmJson.O("type","error","error",LlmJson.O("type",StreamBroken,"message","")));
        return LlmJson.Write(LlmJson.O("content",new object[]{LlmJson.O("type","text","text",text.ToString())},"stop_reason",stop,"stop_details",details,"usage",usage));
    }
    // key (here and in the other two reply parsers): the request's key, for HttpError.
    public static string AnthropicReply(HttpReply r,string key=null){
        var data=LlmJson.Parse(r.Body);
        if(r.Status!=200)throw HttpError("Claude API",r.Status,LlmJson.Str(LlmJson.Obj(data,"error"),"message"),false,key);
        // An error that arrived inside the stream, after the 200: an overload is what HTTP 529 says elsewhere.
        if(LlmJson.Str(data,"type")=="error"){
            var inStream=LlmJson.Obj(data,"error");
            string kind=LlmJson.Str(inStream,"type");
            if(kind=="overloaded_error")throw HttpError("Claude API",529,LlmJson.Str(inStream,"message"),false,key);
            if(kind==StreamBroken)throw new LlmException("Claude API的回覆在完成前中斷，請再問一次。",false);
            string said=Scrub(LlmJson.Str(inStream,"message"),key);
            throw new LlmException("Claude API在回覆途中回報錯誤"+(said.Length>0?"："+(said.Length>200?said.Substring(0,200):said):"。"),false);
        }
        var used=LlmJson.Obj(data,"usage");
        if(used.Count>0){
            long read=Number(used,"cache_read_input_tokens");
            LlmCall.Usage(new LlmUsage{Input=Number(used,"input_tokens")+read+Number(used,"cache_creation_input_tokens"),CacheRead=read,Output=Number(used,"output_tokens")});
        }
        string stop=LlmJson.Str(data,"stop_reason");
        // stop_details names the kind of stop; its category can be null. Where the request carried fallbacks, the
        // fallback model has been tried by the time a refusal arrives here.
        if(stop=="refusal")throw new LlmException(RefusalText("Claude",LlmJson.Str(LlmJson.Obj(data,"stop_details"),"category")),false,true);
        string text=string.Concat(LlmJson.Items(data,"content").Where(b=>LlmJson.Str(b,"type")=="text").Select(b=>LlmJson.Str(b,"text")));
        if(stop=="max_tokens")throw new LlmException("Claude的回覆超過長度上限。",false);
        if(text.Length==0)throw new LlmException("Claude沒有回覆文字。",false);
        return text;
    }

    // OpenAI Responses API: rules as a developer message, then the question; store off. Caching is automatic. No output
    // token limit (the player's decision, 2026-12-09). The thinking level is reasoning.effort. service_tier is always
    // "default", the standard processing: left out, the request runs at whatever the key's project is set to, which
    // can be its faster, dearer tier (the player's decision, 2026-12-11: never a fast mode; docs read that day). A
    // project that does not allow the field answers HTTP 400 naming it, which the player is shown.
    public static string OpenAIBody(string model,string system,string prompt,string effort=LlmRoutes.DefaultApiEffort){
        return LlmJson.Write(LlmJson.O("model",model,
            "input",new object[]{LlmJson.O("role","developer","content",system),LlmJson.O("role","user","content",prompt)},
            "reasoning",LlmJson.O("effort",effort),"service_tier","default","store",false,"stream",true));
    }
    // The streamed reply (stream: true; streaming guide of the API docs, read 2026-12-12): LlmChatGpt.ReadEvents
    // collects the events up to the one that ends the response and reports the text as response.output_text.delta
    // brings it. The response object of response.completed or response.incomplete is then read as an unstreamed
    // reply; a failure inside the stream is no HTTP status.
    public static string OpenAIStreamReply(HttpReply r,string key=null){
        if(r.Status!=200)return OpenAIReply(r,key);
        Dictionary<string,object> end=null;string kind="";var deltas=new StringBuilder();bool any=false;
        foreach(var ev in LlmChatGpt.Events(r.Body)){
            any=true;string type=LlmJson.Str(ev,"type");
            if(type=="response.output_text.delta")deltas.Append(LlmJson.Str(ev,"delta"));
            else if(type=="response.completed" || type=="response.incomplete" || type=="response.failed" || type=="error"){end=ev;kind=type;break;}
        }
        if(end==null){
            // Not a stream after all: a whole response object, as an unstreamed reply has it.
            if(!any && LlmJson.Parse(r.Body).ContainsKey("output"))return OpenAIReply(r,key);
            throw new LlmException("OpenAI的回覆在完成前中斷，請再問一次。",false);
        }
        if(kind=="response.failed" || kind=="error"){
            var e=kind=="error"?(LlmJson.Get(end,"error") is Dictionary<string,object>?LlmJson.Obj(end,"error"):end):LlmJson.Obj(LlmJson.Obj(end,"response"),"error");
            string code=LlmJson.Str(e,"code");
            if(code==StreamBroken)throw new LlmException("OpenAI的回覆在完成前中斷，請再問一次。",false);
            if(OpenAIPolicyCode(code))throw new LlmException(RefusalText("OpenAI",code)+Rephrase,false);
            string said=Scrub(LlmJson.Str(e,"message"),key);
            throw new LlmException("OpenAI API在回覆途中回報錯誤"+(said.Length>0?"："+(said.Length>200?said.Substring(0,200):said):"。"),code=="insufficient_quota");
        }
        var response=LlmJson.Obj(end,"response");
        ReportOpenAIUsage(response);
        if(kind=="response.completed" && OutputText(response).Length==0 && RefusalPart(response)==null && deltas.Length>0)return deltas.ToString();
        return OpenAIReply(new HttpReply{Status=200,Body=LlmJson.Write(response)},key);
    }
    // usage of a Responses API response object: input_tokens counts the cached part too (input_tokens_details).
    public static void ReportOpenAIUsage(Dictionary<string,object> response){
        var used=LlmJson.Obj(response,"usage");
        if(used.Count==0)return;
        LlmCall.Usage(new LlmUsage{Input=Number(used,"input_tokens"),CacheRead=Number(LlmJson.Obj(used,"input_tokens_details"),"cached_tokens"),Output=Number(used,"output_tokens")});
    }
    public static string OpenAIReply(HttpReply r,string key=null){
        var data=LlmJson.Parse(r.Body);
        if(r.Status!=200){
            var error=LlmJson.Obj(data,"error");string code=LlmJson.Str(error,"code");
            if(OpenAIPolicyCode(code))throw new LlmException(RefusalText("OpenAI",code)+Rephrase,false);
            throw HttpError("OpenAI API",r.Status,LlmJson.Str(error,"message"),code=="insufficient_quota",key);
        }
        if(LlmJson.Str(data,"status")=="incomplete"){
            string reason=LlmJson.Str(LlmJson.Obj(data,"incomplete_details"),"reason");
            if(reason=="content_filter")throw new LlmException(RefusalText("OpenAI",reason)+Rephrase,false);
            throw new LlmException("OpenAI的回覆未完成（"+reason+"）。",false);
        }
        string text=OutputText(data);
        if(text.Length==0){
            string declined=RefusalPart(data);
            // The model's words pass the key scrub before the launcher's sentences follow them: its pattern runs to the
            // next whitespace, and those sentences come after the words without any.
            if(declined!=null)throw new LlmException(DeclinedText("OpenAI",Scrub(declined,key))+Rephrase,false);
            throw new LlmException("OpenAI沒有回覆文字。",false);
        }
        return text;
    }
    // The text of a Responses API response object: the output_text parts of its message items.
    public static string OutputText(Dictionary<string,object> response){
        return string.Concat(LlmJson.Items(response,"output").Where(o=>LlmJson.Str(o,"type")=="message")
            .SelectMany(o=>LlmJson.Items(o,"content")).Where(c=>LlmJson.Str(c,"type")=="output_text").Select(c=>LlmJson.Str(c,"text")));
    }

    // Gemini Interactions API (generateContent is labelled legacy in the docs); stateless with store off. No output token
    // limit (the player's decision, 2026-12-09). The thinking level is generation_config.thinking_level (EffortProblem
    // has the models that stop at high). The request never carries service_tier: left out, it runs at the standard
    // tier (docs read 2026-12-11).
    public static string GeminiBody(string model,string system,string prompt,string effort=LlmRoutes.DefaultApiEffort){
        return LlmJson.Write(LlmJson.O("model",model,"system_instruction",system,"input",prompt,
            "generation_config",LlmJson.O("thinking_level",effort),"store",false,"stream",true));
    }
    // One event stream read event by event: take gets each event's JSON (null for one that cannot be read) and returns
    // true once the stream has said its last. A reply that is no event stream (an HTTP error's JSON body) is returned
    // whole; an event stream returns null. One line, one event's data and a plain body are each bounded.
    public static string ReadSse(TextReader reader,Func<Dictionary<string,object>,bool> take){
        var data=new StringBuilder();var line=new StringBuilder();var raw=new StringBuilder();
        bool events=false,plain=false,done=false,cr=false;
        Action<string> one=s=>{
            if(plain){raw.Append(s).Append('\n');if(raw.Length>MaxReplyChars)throw TooLong();return;}
            if(!events){
                if(s.Trim().Length==0)return;
                if(s.TrimStart().StartsWith("{",StringComparison.Ordinal)){plain=true;raw.Append(s).Append('\n');return;}
                events=true;
            }
            if(s.StartsWith("data:",StringComparison.Ordinal)){
                if(data.Length+s.Length>MaxReplyChars)throw TooLong();
                data.Append(s.Substring(5).TrimStart(' ')).Append('\n');return;
            }
            if(s.Length>0 || data.Length==0)return;
            var e=LlmJson.Parse(data.ToString());data.Clear();
            done=take(e.Count==0?null:e);
        };
        var buffer=new char[8192];int n;
        while(!done && (n=reader.Read(buffer,0,buffer.Length))>0){
            for(int i=0;i<n && !done;i++){
                char c=buffer[i];
                if(c=='\n' && cr){cr=false;continue;}
                cr=c=='\r';
                if(c!='\r' && c!='\n'){line.Append(c);if(line.Length>MaxReplyChars)throw TooLong();continue;}
                one(line.ToString());line.Clear();
            }
        }
        if(!done && line.Length>0){one(line.ToString());if(!plain && !done)one("");}
        return plain?raw.ToString():null;
    }
    // The streamed interaction (stream: true; "Streaming interactions" page of the Gemini API docs, read 2026-12-12)
    // as the JSON an unstreamed reply would be: the text of the last model_output step, the status and the usage of
    // interaction.completed. step.start names each step's type by its index; step.delta brings text deltas. An
    // error inside the stream, an event that cannot be read or an early end is marked in_stream for GeminiReply.
    public static string ReadGemini(TextReader reader){
        var live=new LiveText();var text=new StringBuilder();var kinds=new Dictionary<string,string>();string answering=null;
        string status=null;Dictionary<string,object> usage=null,error=null;bool done=false;
        Func<Dictionary<string,object>> broken=()=>LlmJson.O("code",StreamBroken,"message","");
        string plain=ReadSse(reader,e=>{
            if(e==null){error=broken();return true;}
            string type=LlmJson.Str(e,"event_type");
            string index=Convert.ToString(LlmJson.Get(e,"index"),System.Globalization.CultureInfo.InvariantCulture);
            if((type=="step.start" || type=="step.delta") && !(LlmJson.Get(e,"index") is int)){error=broken();return true;}
            if(type=="step.start"){
                string kind=LlmJson.Str(LlmJson.Obj(e,"step"),"type");
                kinds[index]=kind;
                // As the unstreamed reply is read: the answer is the last model_output step.
                if(kind=="model_output"){
                    text.Clear();live.Reset();answering=index;
                    // The step may open with content of its own; the deltas add to it.
                    foreach(var part in LlmJson.Items(LlmJson.Obj(e,"step"),"content")){
                        if(LlmJson.Str(part,"type")!="text")continue;
                        object opening=LlmJson.Get(part,"text");
                        if(!(opening is string)){error=broken();return true;}
                        text.Append((string)opening);live.Add((string)opening);
                    }
                }
            }else if(type=="step.delta"){
                var delta=LlmJson.Obj(e,"delta");
                string kind;
                if(LlmJson.Str(delta,"type").Length==0){error=broken();return true;}
                // Text of a step that never started cannot be placed; text of a step that is not the answer now
                // (a thought, or an earlier output step) is not part of it.
                if(!kinds.TryGetValue(index,out kind)){error=broken();return true;}
                if(LlmJson.Str(delta,"type")!="text" || index!=answering)return false;
                object piece=LlmJson.Get(delta,"text");
                if(!(piece is string)){error=broken();return true;}
                text.Append((string)piece);
                if(text.Length>MaxReplyChars)throw TooLong();
                live.Add((string)piece);
            }else if(type=="error" || (type.Length==0 && e.ContainsKey("error"))){error=LlmJson.Obj(e,"error");done=true;return true;}
            else if(type.Length==0){error=broken();return true;}
            else if(type.StartsWith("interaction.",StringComparison.Ordinal) && type!="interaction.created" && type!="interaction.status_update"){
                var interaction=LlmJson.Obj(e,"interaction");
                status=LlmJson.Str(interaction,"status");
                if(status.Length==0)status=type=="interaction.completed"?"completed":type.Substring("interaction.".Length);
                usage=LlmJson.Obj(interaction,"usage");
                if(usage.Count==0)usage=LlmJson.Obj(e,"usage");
                done=true;return true;
            }
            return false;
        });
        if(plain!=null)return plain;
        if(error!=null)return LlmJson.Write(LlmJson.O("in_stream",true,"error",error));
        if(!done)return LlmJson.Write(LlmJson.O("in_stream",true,"error",broken()));
        return LlmJson.Write(LlmJson.O("status",status,"usage",usage,
            "steps",new object[]{LlmJson.O("type","model_output","content",new object[]{LlmJson.O("type","text","text",text.ToString())})}));
    }
    // The Interactions API's error codes for a request or an answer its content checks turned down (its error object
    // carries a snake_case code). The other 400 codes (invalid_request, failed_precondition...) are not among them.
    static readonly string[] GeminiBlockCodes={"safety","jailbreak","prohibited_content","blocklist","recitation","language","spii","content_blocked"};
    public static string GeminiReply(HttpReply r,string key=null){
        var data=LlmJson.Parse(r.Body);
        if(r.Status!=200){
            var error=LlmJson.Obj(data,"error");string code=LlmJson.Str(error,"code");
            if(Array.IndexOf(GeminiBlockCodes,code)>=0)throw new LlmException(RefusalText("Gemini",code)+Rephrase,false);
            throw HttpError("Gemini API",r.Status,LlmJson.Str(error,"message"),false,key);
        }
        // Something went wrong inside the stream, after the 200: no HTTP status to show.
        if(Equals(LlmJson.Get(data,"in_stream"),true)){
            var inStream=LlmJson.Obj(data,"error");string code=LlmJson.Str(inStream,"code");
            if(Array.IndexOf(GeminiBlockCodes,code)>=0)throw new LlmException(RefusalText("Gemini",code)+Rephrase,false);
            if(code==StreamBroken)throw new LlmException("Gemini API的回覆在完成前中斷，請再問一次。",false);
            string said=Scrub(LlmJson.Str(inStream,"message"),key);
            throw new LlmException("Gemini API在回覆途中回報錯誤"+(said.Length>0?"："+(said.Length>200?said.Substring(0,200):said):"。"),false);
        }
        string status=LlmJson.Str(data,"status");
        if(status.Length>0 && status!="completed")throw new LlmException("Gemini的回覆未完成（"+status+"）。",false);
        // The usage field names are taken from the API reference by memory of its shape and are not confirmed by a
        // real reply: where they are absent, no usage is reported.
        var counted=LlmJson.Obj(data,"usage");
        if(counted.ContainsKey("total_input_tokens") || counted.ContainsKey("total_output_tokens"))
            LlmCall.Usage(new LlmUsage{Input=Number(counted,"total_input_tokens"),CacheRead=Number(counted,"total_cached_tokens"),
                Output=Number(counted,"total_output_tokens")+Number(counted,"total_thought_tokens")});
        var last=LlmJson.Items(data,"steps").LastOrDefault(s=>LlmJson.Str(s,"type")=="model_output");
        string text=last==null?"":string.Concat(LlmJson.Items(last,"content").Where(c=>LlmJson.Str(c,"type")=="text").Select(c=>LlmJson.Str(c,"text")));
        if(text.Length==0)throw new LlmException("Gemini沒有回覆文字。",false);
        return text;
    }

    // The provider's detail is shortened for the advice window. The key is cut out of it first: a key the shortening
    // splits could no longer be matched, and a piece of one without a known prefix would stay in the message.
    static LlmException HttpError(string service,int status,string detail,bool quota,string key){
        detail=Scrub(detail??"",key);
        string d=detail.Length==0?"":"："+(detail.Length>160?detail.Substring(0,160)+"…":detail);
        if(status==401 || status==403)return new LlmException(service+"拒絕這個API key（HTTP "+status+"）"+d,true);
        if(status==404)return new LlmException(service+"找不到指定的模型（HTTP 404）"+d,true);
        if(status==400)return new LlmException(service+"不接受這個請求（HTTP 400）"+d,true);
        if(status==429)return new LlmException(service+(quota?"的額度已用完":"已達速率上限")+"（HTTP 429）"+d,quota);
        return new LlmException(service+"暫時無法使用（HTTP "+status+"）"+d,false);
    }

    public sealed class HttpReply {public int Status; public string Body;}
    static HttpReply Post(string url,Dictionary<string,string> headers,string body,int timeoutMs){
        return Send("POST",url,headers,"application/json","application/json",body,timeoutMs);
    }
    public static HttpReply Send(string method,string url,Dictionary<string,string> headers,string contentType,string accept,string body,int timeoutMs){
        return Send(method,url,headers,contentType,accept,body,timeoutMs,ReadAll);
    }
    // Every reply these services send for one question, an event stream included, is far smaller than this; a reply
    // that runs past it is cut off instead of filling the launcher's memory before the time limit ends it.
    public const int MaxReplyChars=4<<20;
    public static LlmException TooLong(){return new LlmException("模型服務的回覆超過大小上限，已中止。",false);}
    public static string ReadAll(TextReader reader){
        var text=new StringBuilder();var buffer=new char[8192];int n;
        while((n=reader.Read(buffer,0,buffer.Length))>0){
            text.Append(buffer,0,n);
            if(text.Length>MaxReplyChars)throw TooLong();
        }
        return text.ToString();
    }
    // One HTTPS call bounded as a whole by timeoutMs; read takes the response text (all of it, or an event stream up to
    // the event that ends it). Any failure to get a status and body is a non-fatal LlmException.
    public static HttpReply Send(string method,string url,Dictionary<string,string> headers,string contentType,string accept,string body,int timeoutMs,Func<TextReader,string> read,bool live=false){
        var request=(HttpWebRequest)WebRequest.Create(url);
        request.Method=method;request.Accept=accept;
        request.Timeout=timeoutMs;request.ReadWriteTimeout=timeoutMs;request.ServicePoint.Expect100Continue=false;
        // live: the text is shown while it arrives, so the stream is asked for uncompressed. The decompressing reader
        // hands text on only in blocks of a few kilobytes: an answer's text came in bursts seconds apart (seen
        // 2026-12-11: 2 updates in 2.8 s). Every other call keeps compression, the ChatGPT route's event stream included.
        request.AutomaticDecompression=live?DecompressionMethods.None:DecompressionMethods.GZip|DecompressionMethods.Deflate;
        // Said outright: a server may compress a reply to a request that names no encoding at all.
        if(live)request.Headers["Accept-Encoding"]="identity";
        // A followed redirect would send the request again, with our headers (an API key in x-api-key or x-goog-api-key)
        // and possibly the body, to whatever address it names. Only a bare GET, which carries nothing of ours, follows one;
        // any other call gets the 3xx as its reply.
        request.AllowAutoRedirect=body==null && (headers==null || headers.Count==0);
        if(headers!=null)foreach(var h in headers)request.Headers[h.Key]=h.Value;
        var clock=Stopwatch.StartNew();
        // Timeout and ReadWriteTimeout bound single operations, not the whole call; the timer bounds the whole call, and
        // a question that is cancelled (LlmCall) ends it the same way.
        using(new Timer(_=>{try{request.Abort();}catch(Exception){}},null,timeoutMs,Timeout.Infinite))
        using(LlmCall.Token.Register(()=>{try{request.Abort();}catch(Exception){}})){
            try{
                HttpWebResponse response;
                try{
                    if(body!=null){
                        request.ContentType=contentType;
                        var bytes=Encoding.UTF8.GetBytes(body);
                        using(var s=request.GetRequestStream())s.Write(bytes,0,bytes.Length);
                    }
                    response=(HttpWebResponse)request.GetResponse();
                }catch(WebException e){
                    response=e.Response as HttpWebResponse;
                    if(response==null)throw Failure(e);
                }
                using(response)using(var reader=new StreamReader(response.GetResponseStream(),Encoding.UTF8))
                    return new HttpReply{Status=(int)response.StatusCode,Body=read(reader)};
            }
            // Failures while the body is being read, an abort by the timer included.
            catch(WebException e){throw Failure(e);}
            catch(IOException){throw Broken(clock,timeoutMs);}
            catch(ObjectDisposedException){throw Broken(clock,timeoutMs);}
        }
    }
    // Both run on the calling thread, so a call ended by a cancelled question is told apart from a timeout.
    static LlmException Failure(WebException e){
        if(LlmCall.Cancelled)return LlmCall.Stopped();
        if(e.Status==WebExceptionStatus.RequestCanceled || e.Status==WebExceptionStatus.Timeout)return new LlmException("等待模型回覆逾時。",false);
        return new LlmException("無法連線到模型服務（"+e.Status+"）。",false);
    }
    static LlmException Broken(Stopwatch clock,int timeoutMs){
        if(LlmCall.Cancelled)return LlmCall.Stopped();
        return new LlmException(clock.ElapsedMilliseconds>=timeoutMs-100?"等待模型回覆逾時。":"與模型服務的連線在回覆途中中斷。",false);
    }
}

// The player's own Claude Code, run once per question. Verified with Claude Code 2.1.336 against a local capture
// endpoint, on 2026-12-08 with the then fixed --effort low (haiku, sonnet and opus) and on 2026-12-09 at medium and high
// (opus only): with these switches the model request carries no tools and no MCP servers. (The real calls of 2026-12-08
// ran from a shell with another program's settings in its environment, so they do not show a player's setup.)
// Each run is checked again at runtime: the stream-json init record must list no tools and no MCP servers, and the
// answer must take one turn (or two, the second being Claude Code's own single retry after a safety stop; see Reply),
// or the reply is refused. The thinking level is not among the fixed switches: it is the
// player's choice (Efforts), passed as --effort.
static class LlmClaudeCode {
    static readonly string[] Switches={"-p","--safe-mode","--no-session-persistence","--tools","","--strict-mcp-config",
        "--disable-slash-commands","--setting-sources","","--restricted","--permission-prompts","none",
        "--output-format","stream-json","--verbose","--include-partial-messages"};
    // The thinking levels a player can choose, the default first. Medium by default, no low, and every level above it
    // (decided 2026-12-09; every level waits AdvisorHub.TimeoutMs). Opus 5.5, Sonnet 5.5 and Haiku 5.5 take all of them and
    // default to medium themselves; Claude Code lowers a level a model lacks to the highest one it has, and an
    // organization's maxEffortLevel can cap it (code.claude.com/docs/en/model-config, read 2026-12-09). In replays of one
    // advice question that day, Opus 5.5 thought in 1 of 3 runs at low and in 4 of 4 at medium, and skipped thinking once
    // on a short follow-up at medium. Xhigh was not measured, and the one max run gave no answer within 600 seconds.
    public const string DefaultEffort="medium";
    public static readonly string[] Efforts={DefaultEffort,"high","xhigh","max"};
    public static string Effort(string effort){return Array.IndexOf(Efforts,effort)>=0?effort:DefaultEffort;}
    // On the wait: 20 minutes is inferred as enough for Opus 5.5's 128,000 output tokens at the pace of the one max run
    // (about 66,550 thinking tokens in its 600 seconds). Claude Code's own API_TIMEOUT_MS bounds only the wait for response
    // headers, not a streaming answer (code.claude.com/docs/en/env-vars, read 2026-12-09), so it does not end a run sooner.
    // Settings Claude Code ranks above its command line: CLAUDE_CODE_EFFORT_LEVEL comes before --effort
    // (code.claude.com/docs/en/model-config, read 2026-12-09), so a variable in the player's environment would replace
    // the chosen level without a trace in the stream. It is kept from the child.
    static readonly string[] Overrides={"CLAUDE_CODE_EFFORT_LEVEL"};
    // Credentials Claude Code ranks above the subscription login (code.claude.com/docs/en/authentication, read
    // 2026-12-09): with -p an ANTHROPIC_API_KEY in the environment is always used, so this route would bill the key
    // instead of the subscription it is named for. They are kept from the child; CLAUDE_CODE_OAUTH_TOKEN stays, as it
    // is a subscription token too.
    static readonly string[] OtherCredentials={"ANTHROPIC_API_KEY","ANTHROPIC_AUTH_TOKEN","ANTHROPIC_PROFILE",
        "ANTHROPIC_FEDERATION_RULE_ID","ANTHROPIC_ORGANIZATION_ID","ANTHROPIC_WORKSPACE_ID"};
    // Variables that send Claude Code's requests somewhere other than Anthropic's own API, or add headers to them
    // (code.claude.com/docs/en/env-vars, read 2026-12-11). A player who set one for another tool would have the
    // subscription login and the duel go to that address, so they are kept from the child too (decided 2026-12-11).
    // Proxy and certificate variables stay: without them a player behind a proxy could not reach Anthropic at all.
    static readonly string[] Routing={"ANTHROPIC_BASE_URL","ANTHROPIC_CUSTOM_HEADERS",
        "CLAUDE_CODE_USE_BEDROCK","CLAUDE_CODE_USE_MANTLE","CLAUDE_CODE_USE_VERTEX","CLAUDE_CODE_USE_FOUNDRY",
        "CLAUDE_CODE_USE_ANTHROPIC_AWS","CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD"};
    // Anthropic's install page for Claude Code (read 2026-12-11).
    public const string InstallUrl="https://code.claude.com/docs/en/setup";
    public static string Find(){return Which("claude.exe",Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),@".local\bin"));}
    // The first PATH folder holding the program, else the folder its official installer uses.
    public static string Which(string program,string installDir){
        var dirs=(Environment.GetEnvironmentVariable("PATH")??"").Split(';').Select(d=>d.Trim().Trim('"')).Where(d=>d.Length>0).ToList();
        dirs.Add(installDir);
        foreach(var d in dirs){
            try{string exe=Path.Combine(d,program);if(File.Exists(exe))return exe;}catch(ArgumentException){}
        }
        return null;
    }
    public static string Arguments(string model,string systemFile,string effort=DefaultEffort){
        return string.Join(" ",Switches.Concat(new[]{"--effort",Effort(effort),"--model",model,"--system-prompt-file",systemFile}).Select(Quote));
    }
    public static ProcessStartInfo StartInfo(string exe,string model,string systemFile,string work,string effort=DefaultEffort){
        var info=new ProcessStartInfo(exe,Arguments(model,systemFile,effort)){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=work,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=new UTF8Encoding(false),StandardErrorEncoding=new UTF8Encoding(false)};
        foreach(var name in OtherCredentials.Concat(Routing).Concat(Overrides))info.EnvironmentVariables.Remove(name);
        // Fast mode is never used (decided 2026-12-11); this switch is Claude Code's own (same page).
        info.EnvironmentVariables["CLAUDE_CODE_DISABLE_FAST_MODE"]="1";
        return info;
    }
    public static string Ask(string model,string effort,string system,string prompt,int timeoutMs){
        string exe=Find();
        if(exe==null)throw new LlmException("找不到Claude Code（claude.exe）。請到官方安裝頁安裝並先登入一次："+InstallUrl,true);
        // An empty working folder holding only this question's system text; the deck and situation never go on argv.
        string work=Path.Combine(Path.GetTempPath(),"YGO-LAN-LLM");Directory.CreateDirectory(work);
        string systemFile=Path.Combine(work,"system-"+Guid.NewGuid().ToString("N")+".txt");
        try{
            File.WriteAllText(systemFile,system,new UTF8Encoding(false));
            using(var p=Process.Start(StartInfo(exe,model,systemFile,work,effort))){
                string stdout,stderr;
                // --include-partial-messages adds the API's own stream events to the output, one per line: the text
                // deltas are shown as they come. A new message starts the text over (the CLI's own retry after a stop).
                var shown=new PartialText();
                // The stream events are for the showing alone: Reply does not read them, so they are not kept.
                bool exited=Finish(p,prompt,timeoutMs,out stdout,out stderr,line=>{Partial(line,shown);return !line.TrimStart().StartsWith("{\"type\":\"stream_event\"",StringComparison.Ordinal);});
                if(LlmCall.Cancelled)throw LlmCall.Stopped();
                if(!exited)
                    throw new LlmException("等待Claude Code回覆逾時。"+(Effort(effort)==DefaultEffort?"":"思考程度越高越慢，可在「LLM建議設定」調低（下一局生效）。"),false);
                string answer=Reply(stdout,stderr);
                // Reply's own checks come first, with their own words. What ended the showing (a tool use seen only in
                // a stream event, among others) refuses the finished answer too.
                if(shown.Blocked)throw new LlmException("Claude Code的這次回覆沒有通過防作弊檢查（執行中出現工具使用或額外的回合），已拒絕。",false);
                return answer;
            }
        }finally{try{File.Delete(systemFile);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }
    // Runs a started child to its end and collects its output. The input goes in on another thread: a child that never
    // reads it would otherwise block the write (an input larger than the pipe's buffer) and the wait would never start.
    // False when the child is still running at timeoutMs; it is then ended with its own child processes. A question
    // that is cancelled (LlmCall) ends them at once, and the wait returns as for a child that exited by itself.
    // What may be shown of a run while it goes on, under the same conditions Reply sets for the finished run: nothing
    // before the init line has shown that the model is offered no tool and no MCP server, and nothing more once a
    // tool use or a user turn other than the CLI's own safety retry has appeared (Reply then refuses the run).
    public sealed class PartialText {
        public readonly LiveText Live=new LiveText();
        public bool Started,Blocked;
        public int Retries;
    }
    public static void Partial(string line,PartialText shown){
        string text=line.Trim();
        if(shown.Blocked || text.Length==0 || text[0]!='{')return;
        var d=LlmJson.Parse(text);string kind=LlmJson.Str(d,"type");
        if(kind=="system" && LlmJson.Str(d,"subtype")=="init"){
            if(LlmJson.Count(d,"tools")!=0 || LlmJson.Count(d,"mcp_servers")!=0)Block(shown);else shown.Started=true;
        }else if(kind=="user"){
            // One safety retry of the CLI's own is a run Reply accepts; a second one is not.
            if(!(Equals(LlmJson.Get(d,"isSynthetic"),true) && Equals(LlmJson.Get(d,"refusal_retry"),true)) || ++shown.Retries>1)Block(shown);
        }else if(kind=="assistant"){
            if(LlmJson.Items(LlmJson.Obj(d,"message"),"content").Any(b=>LlmJson.Str(b,"type").EndsWith("tool_use",StringComparison.Ordinal)))Block(shown);
        }else if(kind=="stream_event"){
            var e=LlmJson.Obj(d,"event");string type=LlmJson.Str(e,"type");
            if(type=="message_start")shown.Live.Reset();
            else if(type=="content_block_start"){
                if(LlmJson.Str(LlmJson.Obj(e,"content_block"),"type").EndsWith("tool_use",StringComparison.Ordinal))Block(shown);
            }else if(type=="content_block_delta" && shown.Started){
                var delta=LlmJson.Obj(e,"delta");
                if(LlmJson.Str(delta,"type")=="text_delta")shown.Live.Add(LlmJson.Str(delta,"text"));
            }
        }
    }
    static void Block(PartialText shown){shown.Blocked=true;shown.Live.Reset();}
    // The output line by line, each handed to onLine before the next is read. An asynchronous read, as ReadToEndAsync
    // is: a pipe that some other process keeps open holds no thread here.
    static async Task<string> ReadLines(StreamReader reader,Func<string,bool> onLine){
        var all=new StringBuilder();string one;bool full=false;
        while((one=await reader.ReadLineAsync().ConfigureAwait(false))!=null){
            bool keep=true;
            try{keep=onLine(one);}catch(Exception){}
            // The first kept line that does not fit ends the keeping for good: a later, shorter result line must not
            // stand without the lines before it (they may hold a tool use). The run then has no result and is refused.
            if(!keep || full)continue;
            if(all.Length+one.Length>LlmProviders.MaxReplyChars){full=true;continue;}
            all.Append(one).Append('\n');
        }
        return all.ToString();
    }
    // onLine: called with each line of the output as it is written (on the reading thread), where the caller shows
    // the answer while it comes; it says whether the line is kept for the returned output.
    public static bool Finish(Process p,string input,int timeoutMs,out string stdout,out string stderr,Func<string,bool> onLine=null){
        Task<string> errors=p.StandardError.ReadToEndAsync();
        Task<string> output=onLine==null?p.StandardOutput.ReadToEndAsync():ReadLines(p.StandardOutput,onLine);
        var bytes=Encoding.UTF8.GetBytes(input);
        // Every failure here ends in a missing or refused reply anyway; caught so the task never faults unobserved.
        var feed=Task.Run(()=>{try{p.StandardInput.BaseStream.Write(bytes,0,bytes.Length);p.StandardInput.Close();}catch(Exception){}});
        int pid=p.Id;bool exited;
        // Dropped as soon as the wait ends, so a cancel that comes later cannot end another process that got this id.
        using(LlmCall.Token.Register(()=>KillTree(pid)))exited=p.WaitForExit(timeoutMs);
        if(!exited)KillTree(pid);
        Task.WaitAll(new Task[]{feed,output,errors},5000);
        stdout=output.Status==TaskStatus.RanToCompletion?output.Result:"";
        stderr=errors.Status==TaskStatus.RanToCompletion?errors.Result:"";
        return exited;
    }
    // One turn, or two when the second is Claude Code's own retry after its safety classifier stopped the first (decided
    // 2026-12-09, after a replayed follow-up question was stopped once and answered cleanly on the retry): the result
    // counts exactly one safety stop, the stream's only user message is that retry (isSynthetic and refusal_retry), and
    // no turn used a tool. The result is then the retry's answer; the stopped text is not part of it.
    //
    // A run whose result stops on a refusal was stopped by the model's safety check, on its retry too where Claude Code
    // made one (met 2026-12-09: is_error with stop_reason "refusal"; the kind of stop is in the assistant message's
    // stop_details). It is reported as refused, in the launcher's own words, so that the advice hub can ask once more.
    public static string Reply(string stdout,string stderr){
        bool started=false;string result=null,stop="",category="";bool failed=false;int turns=-1,stops=-1,retries=0,others=0,toolUses=0;
        Dictionary<string,object> usage=null;
        foreach(var raw in stdout.Split('\n')){
            string line=raw.Trim();if(line.Length==0 || line[0]!='{')continue;
            var d=LlmJson.Parse(line);string type=LlmJson.Str(d,"type");
            if(type=="system" && LlmJson.Str(d,"subtype")=="init"){
                if(LlmJson.Count(d,"tools")!=0 || LlmJson.Count(d,"mcp_servers")!=0)
                    throw new LlmException("這台電腦上的Claude Code仍向模型開放工具，為了防止作弊已拒絕使用。請更新Claude Code或改用其他接入方式。",true);
                started=true;
            }else if(type=="user"){
                if(Equals(LlmJson.Get(d,"isSynthetic"),true) && Equals(LlmJson.Get(d,"refusal_retry"),true))retries++;else others++;
            }else if(type=="assistant"){
                var message=LlmJson.Obj(d,"message");
                toolUses+=LlmJson.Items(message,"content").Count(b=>LlmJson.Str(b,"type").EndsWith("tool_use",StringComparison.Ordinal));
                string kind=LlmJson.Str(LlmJson.Obj(message,"stop_details"),"category");
                if(kind.Length>0)category=kind;
            }else if(type=="result" && started){
                result=LlmJson.Str(d,"result");failed=Equals(LlmJson.Get(d,"is_error"),true);stop=LlmJson.Str(d,"stop_reason");
                usage=LlmJson.Obj(d,"usage");
                object n=LlmJson.Get(d,"num_turns");turns=n is int?(int)n:-1;
                object s=LlmJson.Get(d,"safety_stops");stops=s is int?(int)s:-1;
            }
        }
        if(usage!=null && usage.Count>0){
            long read=LlmProviders.Number(usage,"cache_read_input_tokens");
            LlmCall.Usage(new LlmUsage{Input=LlmProviders.Number(usage,"input_tokens")+read+LlmProviders.Number(usage,"cache_creation_input_tokens"),
                CacheRead=read,Output=LlmProviders.Number(usage,"output_tokens")});
        }
        if(!started)throw new LlmException("Claude Code沒有正常啟動"+Detail(stderr)+"。請確認已安裝最新版並登入。",true);
        if(result==null)throw new LlmException("Claude Code沒有回覆"+Detail(stderr)+"。",false);
        if(stop=="refusal")throw new LlmException(LlmProviders.RefusalText("Claude",category),false,true);
        if(failed){
            // A login problem in the CLI's own words: "Not logged in · Please run /login", or a subscription session that
            // ran out ("Failed to authenticate: OAuth session expired and could not be refreshed", met 2026-12-10).
            bool login=Regex.IsMatch(result,@"(?i)log ?in|authenticat|oauth");
            // Up to 600 characters: a refusal says what kind it is only after its first sentences (2026-12-09, a
            // safeguard refusal was cut at 160 characters just before that part).
            throw new LlmException("Claude Code回報錯誤："+(result.Length>600?result.Substring(0,600)+"…":result)+
                (login?"。這個接入方式只用你登入的Claude訂閱：請在命令列執行claude登入；只有API key時請改用「Claude API（API key）」。":""),login);
        }
        bool single=turns==1 && retries==0, retried=turns==2 && stops==1 && retries==1;
        if(others>0 || toolUses>0 || !(single || retried))
            throw new LlmException("Claude Code的回覆不只一個回合，也不是它自己的一次安全重試，已拒絕。",false);
        return result;
    }
    static string Detail(string stderr){
        var line=(stderr??"").Split('\n').Select(l=>l.Trim()).FirstOrDefault(l=>l.Length>0 && !l.StartsWith("Warning:"));
        return line==null?"":"（"+(line.Length>120?line.Substring(0,120)+"…":line)+"）";
    }
    public static void KillTree(int pid){
        try{
            using(var kill=Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"taskkill.exe"),"/T /F /PID "+pid){UseShellExecute=false,CreateNoWindow=true}))
                kill.WaitForExit(5000);
        }catch(Exception){}
    }
    // Windows command-line quoting for one argument (CommandLineToArgvW rules).
    public static string Quote(string a){
        if(a.Length>0 && a.IndexOfAny(new[]{' ','\t','"'})<0)return a;
        var s=new StringBuilder("\"");int slashes=0;
        foreach(char c in a){
            if(c=='\\'){slashes++;continue;}
            s.Append('\\',c=='"'?slashes*2+1:slashes);slashes=0;s.Append(c);
        }
        return s.Append('\\',slashes*2).Append('"').ToString();
    }
}
