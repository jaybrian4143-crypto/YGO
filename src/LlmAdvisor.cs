using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

// LLM advice window (2026-12-09: the LLM gives advice and never plays). The game (client/LlmAdvisor.cs) sends through
// the gateway pipe the board as the player's seat sees it, the duel's timeline and the player's own deck list; the
// opponent's hand, deck and face-down cards are never in it. AdvisorPrompt.Compose is the injection hook: every
// question goes to the LLM with the latest snapshot attached, after the earlier questions and answers, so the model
// answers from the current public state and an older answer cannot stand in for it. Questions use the player's own
// route and credentials (LlmProviders), and only when the player sends one.

sealed class AdvisorSnapshot {
    public int Pid,Seat,Turn,Phase;
    public bool MyTurn;
    public string Duel="",Deck="",Situation="";
    public DateTime Received;
    public static bool ValidDuel(string duel){return duel!=null && Regex.IsMatch(duel,"^[0-9a-f]{1,32}$");}
    // Null unless every field has the type and range the game sends.
    public static AdvisorSnapshot From(Dictionary<string,object> m){
        object pid=LlmJson.Get(m,"pid"),seat=LlmJson.Get(m,"seat"),turn=LlmJson.Get(m,"turn"),phase=LlmJson.Get(m,"phase"),myTurn=LlmJson.Get(m,"myTurn");
        string duel=LlmJson.Get(m,"duel") as string,deck=LlmJson.Get(m,"deck") as string,situation=LlmJson.Get(m,"situation") as string;
        if(!(pid is int) || (int)pid<=0 || !(seat is int) || ((int)seat!=0 && (int)seat!=1) || !(turn is int) || (int)turn<0 ||
            !(phase is int) || !(myTurn is bool) || !ValidDuel(duel) || deck==null || situation==null)return null;
        return new AdvisorSnapshot{Pid=(int)pid,Seat=(int)seat,Turn=(int)turn,Phase=(int)phase,MyTurn=(bool)myTurn,
            Duel=duel,Deck=deck,Situation=situation,Received=DateTime.Now};
    }
}

// What the gateway hands over; implemented by AdvisorHub, which moves each call to the UI thread.
interface IAdvisorSink {
    void Snapshot(AdvisorSnapshot snapshot);
    void Event(int pid,string duel,string name);
}

// Answer: null for a question that got none; Error then holds the reason the window showed.
sealed class AdvisorExchange {public string Question,Answer,Error;public DateTime At;public bool AfterEnd;}

static class AdvisorPrompt {
    public const int HistoryExchanges=6, HistoryChars=12000;
    // Steps with a short note each; no request for "reasons" and no conclusion-then-reasons layout, following the
    // refusals doc on reasoning_extraction (Opus 5.5 refused several advice requests with it on 2026-12-09). The
    // rewording was not shown to stop those refusals.
    public const string NextMove="依目前局面，我下一步該怎麼做？請列出具體的操作順序。";
    public const string Rules=
        "你是遊戲王Master Duel的出牌顧問，在對局進行中提供出牌建議。你無法操作遊戲，只提供建議，由玩家自己決定與操作。\n"+
        "- 只依據提供的資訊判斷：玩家的牌組清單與卡片效果、每次提問附上的目前局面與對局時間軸，以及先前的問答。"+
        "目前局面是最新狀態；先前問答提到的局面若與它不同，以目前局面為準。\n"+
        "- 對手的手牌、牌組、額外牌組與蓋放的卡片都是未知的。可以依公開資訊（對手已使用或公開的卡、雙方墓地與除外區、時間軸）估計可能性，"+
        "但要標明只是可能，不可當成已知事實。\n"+
        "- 以繁體中文、純文字回答，不用Markdown符號（例如**、#、表格）。列出具體的下一步或操作順序，每一步用一句話說明它的作用；"+
        "最後提醒要注意的風險（例如對手可能的手坑或蓋牌）。\n"+
        "- 提到卡片時使用資料中的卡名。\n"+
        // The check before answering (the player's decision, 2026-12-12: by instruction, not by a second request). It
        // asks for the finished advice alone: a prompt that asks for the checking itself in the reply is what the
        // refusals doc names as a cause of reasoning_extraction stops.
        "- 送出回答前先自行逐項核對，確認無誤後只輸出最終建議，核對的過程不要寫進回答："+
        "⑴每一步用到的卡確實在目前局面的對應位置（手牌、場上、墓地、除外區、牌組或額外牌組），張數足夠；"+
        "⑵每一步符合該卡效果文字的發動條件、代價、對象與次數限制，召喚所需的素材、等級與召喚權都成立；"+
        "⑶步驟的先後可行，前一步的結果確實讓下一步成立，沒有用到已經離開原位置的卡；"+
        "⑷與時間軸一致：依時間軸算出這回合已經用掉的通常召喚與各效果的次數，再依卡片效果文字判斷次數限制是否已經用盡、是否還有可用的通常召喚；"+
        "⑸沒有把對手未公開的資訊當成已知。"+
        "發現問題就修正後再回答；仍無法確定的地方，在該步驟照實說明不確定。\n"+
        "- 卡片效果文字說明的是效果的內容與結果。遊戲畫面上要求選擇的先後順序可能與文字的敘述順序不同，"+
        "說明操作時以效果的結果為準，不要斷言畫面上選擇的先後。\n"+
        "資料說明：局面與時間軸以英文標示（YOU＝玩家、OPPONENT＝對手、Hand＝手牌、Field＝場上、GY＝墓地、Banished＝除外區、"+
        "Deck＝牌組、Extra Deck＝額外牌組）；卡名格式為「遊戲語言名稱 / 英文名稱」；卡片效果為英文原文。";
    // A model now and then writes its working notes into the reply itself, under a tag such as <thinking_mode> (met
    // 2026-12-11 on the Claude subscription route: the tag, notes in English, then the answer with no closing tag).
    // A reply that opens with such a tag loses the notes: up to the closing tag when there is one. Without one the
    // answer, asked for in Chinese, starts at the first Chinese character when that follows the end of a sentence or
    // of a line (as met), and otherwise at the start of that character's line, so an answer that opens with a number
    // or an English word keeps it. Any other reply is left as it is, and so is one with nothing after the notes.
    // The text of an answer still being written, as the window may show it: nothing while it opens with a tag (or may
    // yet turn out to), since Final would take notes out of it once it is whole.
    public static string Showable(string soFar){
        return soFar==null || soFar.TrimStart().StartsWith("<",StringComparison.Ordinal)?"":soFar;
    }
    public static string Final(string answer){
        if(answer==null)return null;
        string t=answer.TrimStart();
        var open=System.Text.RegularExpressions.Regex.Match(t,@"\A<(think[a-z_]*)>",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if(!open.Success)return answer;
        string name=open.Groups[1].Value,rest;
        int close=t.IndexOf("</"+name+">",StringComparison.OrdinalIgnoreCase);
        if(close>=0)rest=t.Substring(close+name.Length+3);
        else{
            int i=open.Length;
            while(i<t.Length && !(t[i]>=0x4E00 && t[i]<=0x9FFF) && t[i]!='「')i++;
            if(i>=t.Length)return answer;
            int j=i;
            while(j>open.Length && (t[j-1]==' ' || t[j-1]=='\t'))j--;
            char before=j>open.Length?t[j-1]:'\n';
            bool sentence=(before=='.' && !(j-2>=open.Length && char.IsDigit(t[j-2]))) || before=='!' || before=='?';
            if(!sentence && before!='\n' && before!='\r')i=Math.Max(open.Length,t.LastIndexOf('\n',i)+1);
            rest=t.Substring(i);
        }
        rest=rest.TrimStart();
        return rest.Length==0?answer:rest;
    }
    static readonly string[] Phases={"抽牌階段","準備階段","主要階段1","戰鬥階段","主要階段2","結束階段"};
    public static string Phase(int phase){return phase>=0 && phase<Phases.Length?Phases[phase]:"階段"+phase;}
    public static string Label(AdvisorSnapshot s){return "第"+s.Turn+"回合 "+(s.MyTurn?"你的回合":"對手的回合")+" "+Phase(s.Phase);}

    // The injection hook. system: the rules and, once the game has sent it, the player's deck list with card texts
    // (the same for a whole duel). prompt: the earlier exchanges (trimmed), then the latest snapshot, then the question.
    // Nothing else reaches the model, and no question goes out without the snapshot block.
    public static void Compose(AdvisorSnapshot snapshot,bool ended,IList<AdvisorExchange> history,string question,out string system,out string prompt){
        var s=new StringBuilder(Rules);
        if(snapshot!=null && snapshot.Deck.Trim().Length>0)s.Append("\n\n").Append(snapshot.Deck.TrimEnd());
        system=s.ToString();
        var p=new StringBuilder();
        var kept=Trim(history);
        if(kept.Count>0){
            p.Append("【先前的問答】（舊到新；當時的局面可能已經改變）\n");
            foreach(var x in kept)p.Append("玩家：").Append(x.Question.Trim()).Append("\n顧問：").Append(x.Answer.Trim()).Append("\n\n");
        }
        p.Append("【目前局面】（啟動器在每次提問時自動附上的最新公開資訊；與先前問答不同時，以此為準）\n");
        if(snapshot==null)p.Append("目前沒有對局資料：遊戲尚未送出局面。\n");
        else{
            p.Append(Label(snapshot)).Append("（").Append(snapshot.Received.ToString("HH:mm:ss")).Append("更新）\n");
            if(ended)p.Append("這場對局已經結束，以下是結束時的局面。\n");
            p.Append(snapshot.Situation.TrimEnd()).Append('\n');
        }
        p.Append("\n【玩家現在的問題】\n").Append(question.Trim());
        prompt=p.ToString();
    }
    // The newest exchanges, at most HistoryExchanges and about HistoryChars characters (the newest one always stays).
    static List<AdvisorExchange> Trim(IList<AdvisorExchange> history){
        var kept=new List<AdvisorExchange>();int chars=0;
        if(history==null)return kept;
        for(int i=history.Count-1;i>=0 && kept.Count<HistoryExchanges;i--){
            int n=history[i].Question.Length+history[i].Answer.Length;
            if(kept.Count>0 && chars+n>HistoryChars)break;
            chars+=n;kept.Insert(0,history[i]);
        }
        return kept;
    }
}

// One question on its way: what was asked, and the switch that ends its call (LlmCall). The switch is never disposed:
// it may be thrown from another thread after the call is over, and it holds no timer or wait handle.
sealed class AdvisorCall {
    public readonly AdvisorExchange Exchange;
    public readonly CancellationTokenSource Stop=new CancellationTokenSource();
    // Set on the UI thread the moment the question is given up (cancel, or its conversation closing), before Stop is
    // cancelled on another thread: the asking thread must not start the automatic re-ask in between.
    public volatile bool Dropped;
    // The tokens of the answer, when the route reports them (the last attempt's, after an automatic re-ask).
    public volatile LlmUsage Usage;
    public AdvisorCall(AdvisorExchange exchange){Exchange=exchange;}
}

// One game process of this Windows user. UI thread only.
sealed class AdvisorSession {
    public readonly int Pid;
    public AdvisorSnapshot Latest;
    public string Duel="";
    // Model: the route and model of this duel's questions, with the thinking level where the route offers one
    // (LlmRoutes.Label), fixed when the hub first hears of the duel: at its start, or at the first F9 of a game that
    // had not opened the window before (Unavailable: why that route cannot answer). Ended: the duel is over. Kept: it
    // ended with a transcript folder set, so its conversation stays open for questions about it until the next duel.
    // Closed: its conversation has been saved or deleted.
    public string Model="",Unavailable;
    public bool Ended,Kept,Closed;
    public DateTime AskedAt,EndedAt;
    public readonly List<AdvisorExchange> History=new List<AdvisorExchange>();
    // Every question of this duel in the order answered, also one that got no answer (refused, timed out, no usable
    // route): this is what the transcript holds. History, the answered ones, alone feeds AdvisorPrompt.Compose, so a
    // question without an answer never goes into a later question.
    public readonly List<AdvisorExchange> Record=new List<AdvisorExchange>();
    // The question that is out, from Ask until its answer or failure is back. A cancel (AdvisorHub.Cancel) or a
    // conversation that closes first (AdvisorHub.Close) records it as unanswered and ends its call; an answer that still
    // comes then is not kept.
    internal AdvisorCall Out;
    public bool Busy{get{return Out!=null;}}
    // Something of this duel to save: a transcript is written only then.
    public bool Asked{get{return Record.Count>0 || Out!=null;}}
    public AdvisorForm Form;
    // An answer came in after its duel's conversation was closed and cleared, and the window shows it once: the next
    // duel clears the window's log. The exchange itself is kept nowhere.
    internal bool LateShown;
    internal LlmAsk Answerer;
    internal Process Game;
    public AdvisorSession(int pid){Pid=pid;}
}

// What one read of the settings gives a duel: the label shown for it (LlmRoutes.Label) and its answerer, or why there
// is none. Both come from the same LlmSettings, so the window never names a route other than the one that answers.
sealed class AdvisorPick {
    public string Label="",Problem;
    public LlmAsk Ask;
    public static AdvisorPick From(LlmSettings settings){
        var pick=new AdvisorPick{Label=LlmRoutes.Label(settings)};
        try{pick.Ask=LlmProviders.For(settings);}
        catch(LlmException e){pick.Problem=e.Message;}
        return pick;
    }
}

sealed class AdvisorHub : IAdvisorSink, IDisposable {
    // Each question waits up to 20 minutes on every route and thinking level (the player's decision, 2026-12-09), in whole
    // minutes since the window shows minutes. A pending question blocks the next one until its answer is back or the
    // player cancels it (Cancel; the player's decision, 2026-12-11).
    public const int TimeoutMs=1200000;
    readonly SynchronizationContext ui;
    readonly Func<LlmAsk> resolve;
    readonly Func<string> route,records;
    readonly Func<AdvisorPick> pick;
    readonly string fallback;
    // The transcript folder of the last read of the setting that worked (null: none set). A later read that fails, the
    // settings file being held by another program, uses it, so no conversation is deleted over a setting that could
    // not be read.
    string lastFolder;
    bool disposing;
    internal int Sessions{get{return sessions.Count;}}
    readonly Dictionary<int,AdvisorSession> sessions=new Dictionary<int,AdvisorSession>();
    // ui: the launcher's UI thread; resolve: the player's route, read when each duel starts; route: its route and model
    // for the window; records: the folder for duel transcripts ("" or none: delete them), read when each duel starts
    // and ends and again when its conversation closes; fallback: where a transcript goes when that folder cannot be
    // written (AdvisorRecord.FallbackFolder), none to delete it then; pick: a duel's label and answerer from one read
    // of the settings, used for each duel in place of route and resolve when given (the launcher gives it, so the two
    // cannot come from different reads; route still tells the window what the settings say now).
    public AdvisorHub(SynchronizationContext ui,Func<LlmAsk> resolve,Func<string> route,Func<string> records=null,string fallback=null,
                      Func<AdvisorPick> pick=null){
        if(ui==null)throw new ArgumentNullException("ui");
        this.ui=ui;this.resolve=resolve;this.route=route;this.records=records;this.fallback=fallback;this.pick=pick;
    }
    public string RouteName(){try{return route();}catch(Exception){return "";}}
    public void Snapshot(AdvisorSnapshot snapshot){ui.Post(_=>OnSnapshot(snapshot),null);}
    public void Event(int pid,string duel,string name){ui.Post(_=>OnEvent(pid,duel,name),null);}
    // The session of one game process (created on first use). UI thread only.
    public AdvisorSession Session(int pid){
        AdvisorSession s;
        if(!sessions.TryGetValue(pid,out s)){sessions[pid]=s=new AdvisorSession(pid);Watch(s);}
        return s;
    }
    // A game that exits closes its duel's conversation even without an end event (the game closed or crashed in a duel).
    void Watch(AdvisorSession s){
        try{
            s.Game=Process.GetProcessById(s.Pid);
            s.Game.Exited+=(o,e)=>ui.Post(_=>{if(Current(s))Forget(s);},null);
            s.Game.EnableRaisingEvents=true;
        }catch(Exception){}  // gone already or not watchable: the window's own check, the next duel or the launcher's exit closes it
    }
    bool Current(AdvisorSession s){AdvisorSession now;return sessions.TryGetValue(s.Pid,out now) && now==s;}
    // A new duel id starts a new conversation: questions about one duel never carry into the next. The route and model
    // are fixed here for the whole duel, so a settings change waits for the next duel and no conversation switches models.
    void Follow(AdvisorSession s,string duel){
        if(s.Duel==duel)return;
        if(s.Duel.Length>0)Close(s);  // kept open for questions, without an end event, or waiting for its last answer
        s.Duel=duel;s.Ended=s.Kept=s.Closed=false;s.EndedAt=default(DateTime);s.Latest=null;s.History.Clear();s.Record.Clear();
        s.Model="";s.Answerer=null;s.Unavailable=null;
        try{
            if(pick==null){s.Model=RouteName();s.Answerer=resolve();}
            else{var picked=pick();s.Model=picked.Label??"";s.Answerer=picked.Ask;s.Unavailable=picked.Problem;}
        }
        catch(LlmException e){s.Unavailable=e.Message;}
        catch(Exception e){s.Unavailable="LLM建議發生錯誤（"+e.GetType().Name+"）。";}
        // The transcript folder is read once now, so a read that fails when this duel ends has this one to go by.
        string unread;Folder(out unread);
        bool late=s.LateShown;
        s.LateShown=false;
        if(Alive(s)){if(late)s.Form.Cleared(AdvisorForm.NewDuelNote);else s.Form.NewDuel();}
    }
    static bool Alive(AdvisorSession s){return s.Form!=null && !s.Form.IsDisposed;}
    // Queued before the hub was disposed and run after it: dropped, or it would open a session nothing closes.
    void OnSnapshot(AdvisorSnapshot snapshot){
        if(disposing)return;
        var s=Session(snapshot.Pid);
        Follow(s,snapshot.Duel);
        if(s.Ended)return;  // nothing of a duel is kept after its end; the game sends its last board before the end event
        s.Latest=snapshot;
        if(Alive(s))s.Form.ShowState();
    }
    void OnEvent(int pid,string duel,string name){
        if(disposing)return;
        var s=Session(pid);
        if(name=="begin" || name=="toggle")Follow(s,duel);
        else if(name=="end" && s.Duel==duel && !s.Ended){
            s.Ended=true;s.EndedAt=DateTime.Now;
            // With a folder set the conversation stays open for questions about this duel until the next one; without one
            // it is deleted now, or once a pending answer is back.
            string problem;
            s.Kept=Folder(out problem)!=null;
            if(s.Kept){if(Alive(s))s.Form.Note(EndNote(s));}
            else if(!s.Busy)Close(s);
        }
        if(name=="toggle"){
            if(!Alive(s))s.Form=new AdvisorForm(this,s);
            s.Form.Toggle();
        }else if(Alive(s))s.Form.ShowState();
    }
    // What the window says when a duel ends with a transcript folder set. Nothing is promised to a duel without a
    // question so far: its transcript is written only if one is asked before the next duel.
    public static string EndNote(AdvisorSession s){
        return s.Latest==null?"── 對局結束：沒有收到這一局的局面 ──":
            s.Asked?"── 對局結束：可以繼續問這一局；下一局開始時，對話紀錄會存到設定的資料夾 ──":
            "── 對局結束：可以繼續問這一局；有提問的話，下一局開始時會把對話紀錄存到設定的資料夾 ──";
    }
    // A question can go out: the duel's first board is in (without it a question would carry no board and no deck), no
    // other question of this game is pending, and the duel is on or kept open after its end. The window's buttons follow it.
    public static bool CanAsk(AdvisorSession s){
        return !s.Busy && !s.Closed && (!s.Ended || s.Kept) && s.Duel.Length>0 && s.Latest!=null;
    }
    // Sends the question with the latest snapshot (AdvisorPrompt.Compose) on the route fixed for this duel, when CanAsk.
    public bool Ask(AdvisorSession s,string question){
        if(!CanAsk(s) || question==null || question.Trim().Length==0)return false;
        string system,prompt;
        AdvisorPrompt.Compose(s.Latest,s.Ended,s.History,question,out system,out prompt);
        s.AskedAt=DateTime.UtcNow;
        string used=s.Model,unavailable=s.Unavailable;
        var answerer=s.Answerer;
        var call=s.Out=new AdvisorCall(new AdvisorExchange{Question=question,At=DateTime.Now,AfterEnd=s.Ended});
        string newest=null;int queued=0;
        new Thread(()=>{
            string answer=null,error=null;
            try{
                if(answerer==null)error=(unavailable??"尚未設定LLM建議。")+"接入方式與模型的變更從下一局開始生效。";
                // A route that streams shows its text as it is written; the finished answer then takes its place.
                // Only the newest text waits for the UI thread, in one queued call: a busy window is not sent a
                // copy of the whole answer for every update it missed.
                else answer=AdvisorPrompt.Final(LlmCall.Run(call.Stop.Token,()=>LlmCall.Watch(
                    text=>{
                        Interlocked.Exchange(ref newest,text);
                        if(Interlocked.Exchange(ref queued,1)!=0)return;
                        ui.Post(_=>{
                            Interlocked.Exchange(ref queued,0);
                            string now=Interlocked.Exchange(ref newest,null);
                            if(now!=null && s.Out==call && Alive(s))s.Form.Preview(AdvisorPrompt.Showable(now));
                        },null);
                    },
                    usage=>call.Usage=usage,
                    ()=>Answer(s,call,answerer,system,prompt))));
            }
            catch(LlmException e){error=e.Message;}
            catch(Exception e){error="LLM建議發生錯誤（"+e.GetType().Name+"）。";}
            ui.Post(_=>Answered(s,call,answer,error,used),null);
        }){IsBackground=true,Name="LLM advice"}.Start();
        return true;
    }
    // One question on the asking thread. An answer the model's safety check stopped (LlmException.Refused, the two
    // Claude routes) is asked for once more, unchanged (the player's decision, 2026-12-11): such a stop also hits
    // ordinary questions about a duel, and Claude Code's own retry of one was answered (a replay on 2026-12-09), though
    // Anthropic's documentation says the same request is usually stopped again. Once only, inside the question's own
    // time limit, and not after a cancel. The window says so meanwhile; each attempt is a request of its own.
    string Answer(AdvisorSession s,AdvisorCall call,LlmAsk answerer,string system,string prompt){
        var clock=Stopwatch.StartNew();
        try{return answerer(system,prompt,TimeoutMs);}
        catch(LlmException first){
            if(!first.Refused)throw;
            int left=TimeoutMs-(int)clock.ElapsedMilliseconds;
            if(!CanReask(left,call.Dropped || LlmCall.Cancelled))throw new LlmException(first.Message+AskAgainHint,false);
            ui.Post(_=>{if(s.Out==call && Alive(s))s.Form.Note(ReaskNote);},null);
            try{return answerer(system,prompt,left);}
            catch(LlmException second){
                if(call.Dropped || LlmCall.Cancelled)throw;
                if(second.Refused)throw new LlmException(second.Message+"已自動重問一次，仍被中止。"+AskAgainHint,false);
                throw new LlmException("第一次被模型的安全機制中止，自動重問時失敗："+second.Message,second.Fatal);
            }
        }
    }
    // The line under an answer: how long the question took, and the tokens where the route reports them.
    internal static string Stats(double seconds,LlmUsage u){
        var plain=System.Globalization.CultureInfo.InvariantCulture;
        string took="耗時"+Math.Max(0,Math.Round(seconds)).ToString("0",plain)+"秒";
        if(u==null)return "（"+took+"）";
        return "（"+took+"；輸入"+u.Input.ToString("N0",plain)+" tokens"+(u.CacheRead>0?"，其中"+u.CacheRead.ToString("N0",plain)+"由快取讀取":"")+
            "；輸出"+u.Output.ToString("N0",plain)+" tokens，含思考）";
    }
    internal const string LastAnswerNote="（對局結束時還在等的最後一個回答，不會保留：）";
    internal const int ReaskMinMs=60000;
    internal const string ReaskNote="（模型的安全機制中止了這次回覆，正在自動重問一次…）";
    internal const string AskAgainHint="可以直接再問一次，或換個問法。";
    internal static bool CanReask(int leftMs,bool cancelled){return !cancelled && leftMs>=ReaskMinMs;}
    void Answered(AdvisorSession s,AdvisorCall call,string answer,string error,string used){
        // No longer this session's question: it was cancelled, or its conversation closed. Either recorded it as
        // unanswered and may have let the next question out, which this late result must not touch.
        if(s.Out!=call)return;
        // The reason kept for the transcript has its paths cut: the file may be passed on, and a path in a program's
        // error text can hold the Windows user name. The window shows the reason as it came.
        var x=call.Exchange;
        x.Answer=answer;x.Error=answer==null?LlmAntigravity.Scrub(error??""):null;
        s.Record.Add(x);
        if(answer!=null)s.History.Add(x);
        // Dropped only now: the session reads as busy until its record holds this question.
        s.Out=null;
        // A duel that ended while this question was out, and is not kept open, closes now. The window said it was
        // waiting for this answer, so the answer is shown once more after the log is cleared; it is not kept.
        if(s.Ended && !s.Kept && !s.Closed){
            Close(s);
            s.LateShown=true;
            if(Alive(s)){
                s.Form.Note(LastAnswerNote+Environment.NewLine+"你："+x.Question.Trim());
                s.Form.ShowAnswer(answer,error,used,Stats((DateTime.Now-x.At).TotalSeconds,call.Usage));
            }
            return;
        }
        if(Alive(s))s.Form.ShowAnswer(answer,error,used,Stats((DateTime.Now-x.At).TotalSeconds,call.Usage));
    }
    // The player gave up waiting: the question is recorded as unanswered and its call is ended, so the next question
    // can go out at once. False when no question is out.
    public bool Cancel(AdvisorSession s){
        var call=s.Out;
        if(call==null)return false;
        s.Out=null;
        call.Exchange.Error=LlmCall.CancelledText;
        s.Record.Add(call.Exchange);
        End(call);
        // As in Answered: a duel that ended meanwhile, and is not kept open, was waiting only for this question.
        if(s.Ended && !s.Kept && !s.Closed){Close(s);return true;}
        if(Alive(s))s.Form.Note("（"+LlmCall.CancelledText.TrimEnd('。')+"）");
        return true;
    }
    // Ends a call that is still out. Not on the UI thread: ending a Claude Code or Antigravity run waits for its
    // processes to go. At the launcher's exit it is done here, so that no run outlives the launcher.
    void End(AdvisorCall call){
        call.Dropped=true;
        if(disposing){try{call.Stop.Cancel();}catch(Exception){}}
        else ThreadPool.QueueUserWorkItem(_=>{try{call.Stop.Cancel();}catch(Exception){}});
    }
    // The transcript folder set now, or null for none. When the setting cannot be read, problem says why and the folder
    // of the last read that worked stands in (lastFolder).
    string Folder(out string problem){
        problem=null;
        if(records==null)return null;
        try{string folder=records();return lastFolder=string.IsNullOrEmpty(folder)?null:folder;}
        catch(Exception e){problem=e.GetType().Name;return lastFolder;}
    }
    // The settings dialog saved this transcript folder ("" for none): it is what a duel's end goes by from now on, also
    // when the setting cannot be read then.
    public void FolderSaved(string folder){lastFolder=string.IsNullOrEmpty(folder)?null:folder;}
    // Ends a duel's conversation. With a folder set and at least one question, the questions, the answers (or why there
    // was none), the deck and the last board go to a new transcript there, or in the fallback folder when that fails
    // (SaveElsewhere); then the conversation, the board and the window's log are dropped either way.
    void Close(AdvisorSession s){
        if(s.Closed)return;
        s.Ended=true;
        // A question still out is recorded as unanswered and its call is ended: an answer would belong to a closed
        // conversation, and the next duel's first question should not have to wait for it.
        var unanswered=s.Out;
        if(unanswered!=null){unanswered.Exchange.Error="這一局的對話結束時還沒有回答。";s.Record.Add(unanswered.Exchange);s.Out=null;End(unanswered);}
        // Kept: the duel ended with a folder set, and its end note spoke of a transcript.
        string note=s.Kept?"── 對局結束：這一局沒有提問，沒有產生對話紀錄 ──":"── 對局結束 ──";
        if(s.Asked){
            string problem,folder=Folder(out problem);
            if(folder!=null){
                DateTime ended=s.EndedAt!=default(DateTime)?s.EndedAt:DateTime.Now;
                try{note="── 對話紀錄已存為"+Path.GetFileName(AdvisorRecord.Write(folder,s,ended))+"，並已從這裡清除 ──";}
                // No path in the note: it may hold the Windows user name.
                catch(Exception e){note=SaveElsewhere(s,ended,e);}
            }
            // Unreadable now and never read in this launcher run: whether the player wanted a transcript is not known.
            else if(problem!=null)note="── 無法讀取對話紀錄的存放設定（"+problem+"），對話紀錄已刪除 ──";
            else note="── 對局結束：對話紀錄已刪除 ──";
        }
        s.History.Clear();s.Record.Clear();s.Latest=null;s.Answerer=null;
        s.Closed=true;
        if(Alive(s)){
            s.Form.Cleared(note);
            if(unanswered!=null)s.Form.Note("（上一個問題還沒有回答，已取消）");
        }
    }
    // The chosen folder could not be written (missing, read-only, disk full): the transcript goes to the fallback folder,
    // shown in the settings dialog (the player's decision, 2026-12-10). Only when that fails too, as it may on the same
    // full disk, is the conversation deleted.
    string SaveElsewhere(AdvisorSession s,DateTime ended,Exception first){
        string reasons=first.GetType().Name;
        if(fallback!=null){
            try{return "── 無法存到設定的資料夾（"+reasons+"），已改存到備用資料夾："+Path.GetFileName(AdvisorRecord.Write(fallback,s,ended))+
                "（位置見啟動器的「LLM建議設定」），並已從這裡清除 ──";}
            catch(Exception e){reasons+="、"+e.GetType().Name;}
        }
        return "── 對話紀錄無法存到設定的資料夾"+(fallback!=null?"或備用資料夾":"")+"（"+reasons+"），已刪除 ──";
    }
    // The game is gone: its conversation is closed and its window goes.
    public void Forget(AdvisorSession s){
        Close(s);
        if(Current(s))sessions.Remove(s.Pid);
        if(s.Game!=null){s.Game.Dispose();s.Game=null;}
        if(Alive(s))s.Form.Close();
    }
    public void Dispose(){
        disposing=true;
        foreach(var s in sessions.Values.ToList())Forget(s);
    }
}

// A duel's transcript in the folder the player chose in the launcher's settings (LlmSettings.Transcripts): the questions
// and answers, then the deck and the last board with the duel's timeline, as the questions carried them.
static class AdvisorRecord {
    // Where a transcript goes when the chosen folder cannot be written: beside llm.json in the launcher's profile.
    public static string FallbackFolder(string profile){return Path.Combine(profile,"llm-transcripts");}
    public static string Text(AdvisorSession s,DateTime ended){
        var t=new StringBuilder("YGO 區網版 LLM出牌建議對話紀錄\n");
        t.Append("結束時間：").Append(ended.ToString("yyyy-MM-dd HH:mm:ss")).Append('\n');
        t.Append("接入方式與模型：").Append(s.Model.Length>0?s.Model:"（未設定）").Append('\n');
        t.Append("對局編號：").Append(s.Duel).Append('\n');
        if(s.Latest!=null)t.Append("最後局面：").Append(AdvisorPrompt.Label(s.Latest)).Append("（").Append(s.Latest.Received.ToString("HH:mm:ss")).Append("更新）\n");
        int unanswered=s.Record.Count(x=>x.Answer==null);
        t.Append("\n==== 問答（").Append(s.Record.Count-unanswered).Append("則").Append(unanswered>0?"；未取得回答"+unanswered+"則":"").Append("）====\n");
        foreach(var x in s.Record){
            t.Append("\n[").Append(x.At.ToString("HH:mm:ss")).Append("] 你").Append(x.AfterEnd?"（對局結束後）":"").Append("：\n").Append(x.Question.Trim()).Append('\n');
            if(x.Answer!=null)t.Append("\n顧問：\n").Append(x.Answer.Trim()).Append('\n');
            else t.Append("\n（未取得回答）").Append(x.Error.Trim()).Append('\n');
        }
        if(s.Latest!=null){
            if(s.Latest.Deck.Trim().Length>0)t.Append("\n==== 你的牌組 ====\n").Append(s.Latest.Deck.TrimEnd()).Append('\n');
            t.Append("\n==== 最後的局面與對局時間軸 ====\n").Append(s.Latest.Situation.TrimEnd()).Append('\n');
        }
        return t.ToString().Replace("\r\n","\n").Replace("\n","\r\n");
    }
    // A new file named by the end time; an existing file is never overwritten.
    public static string Write(string folder,AdvisorSession s,DateTime ended){
        string text=Text(s,ended),stem=Path.Combine(folder,"YGO-LLM-"+ended.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(folder);
        for(int i=1;i<100;i++){
            string path=stem+(i==1?"":"-"+i)+".txt";
            FileStream file;
            try{file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);}
            catch(IOException){if(File.Exists(path))continue;throw;}
            // A write that fails part way (a full disk) leaves no partial transcript behind.
            try{using(file)using(var w=new StreamWriter(file,new UTF8Encoding(true)))w.Write(text);}
            catch{try{File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}throw;}
            return path;
        }
        throw new IOException("Too many transcripts at the same time.");
    }
}

// Semi-transparent, topmost panel over the game window, at its left edge at first (the player's decision, 2026-12-11).
// It shows only while the game or the launcher is in front and follows the game window. Dragging the title bar, the
// status line or a free margin slides it anywhere inside the game's client area; dragging its rim resizes it there, and
// the slider in the title bar sets how opaque it is. Its spot is kept as a share of the free space in the client area,
// so it survives a resize of the game window. Its height follows the game window's until the player sets a size, which
// then stays. A panel opened later in this launcher run starts at the same spot, size and opacity; they are not saved,
// so a restarted launcher starts over. The model cannot be changed here: each duel keeps the one it started with
// (AdvisorHub).
sealed class AdvisorForm : Form {
    readonly AdvisorHub hub;
    readonly AdvisorSession session;
    readonly Label title=new Label{Text="  LLM出牌建議（F9 開關）",TextAlign=ContentAlignment.MiddleLeft,Dock=DockStyle.Fill,Cursor=Cursors.SizeAll};
    readonly Label status=new Label{Dock=DockStyle.Top,Height=64,Padding=new Padding(8,4,8,0),Cursor=Cursors.SizeAll};
    readonly Button close=new Button{Text="×",Dock=DockStyle.Right,Width=40,FlatStyle=FlatStyle.Flat,TabStop=false};
    readonly TextBox log=new TextBox{Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Vertical,Dock=DockStyle.Fill,BorderStyle=BorderStyle.None};
    readonly TextBox input=new TextBox{Multiline=true,AcceptsReturn=true,Dock=DockStyle.Fill,BorderStyle=BorderStyle.FixedSingle};
    readonly Button next=new Button{Text="建議下一步",FlatStyle=FlatStyle.Flat}, view=new Button{Text="注入內容",FlatStyle=FlatStyle.Flat},
        send=new Button{Text="送出",FlatStyle=FlatStyle.Flat};
    readonly System.Windows.Forms.Timer timer=new System.Windows.Forms.Timer{Interval=500};
    Process game;
    readonly TrackBar fade=new TrackBar{Minimum=MinOpacity,Maximum=100,TickStyle=TickStyle.None,AutoSize=false,Dock=DockStyle.Right,Width=84,
        TabStop=false,SmallChange=5,LargeChange=10};
    // The size of the text in the conversation and the input box, a point per click.
    readonly Button smaller=new Button{Text="A-",Dock=DockStyle.Right,Width=32,FlatStyle=FlatStyle.Flat,TabStop=false},
        larger=new Button{Text="A+",Dock=DockStyle.Right,Width=32,FlatStyle=FlatStyle.Flat,TabStop=false};
    readonly ToolTip tips=new ToolTip();
    bool wasBusy;        // whether a question was out when the state was last shown
    DateTime idleSince;  // when the send button last went from cancelling back to sending
    bool wanted,placed,dragging;
    int fitted;  // the client height the panel's height was last fitted to
    int natural; // the default width, kept so that it comes back when a narrow game window grows again
    PointF spot;
    Size dragFrom;  // the panel's size when the move or resize in progress began
    Size? chosen;   // the size the player set by dragging the rim; from then on the height no longer follows the game's
    static PointF? lastSpot;
    static Size? lastSize;
    static int lastOpacity=88;  // percent
    static int lastText=10;     // points
    internal const int MinText=8,MaxText=22;
    internal static int TextSize(int now,int step){return Math.Max(MinText,Math.Min(MaxText,now+step));}
    // The rim that resizes is the form's own padding: only there do mouse messages reach the form, not a child control.
    internal const int Band=6,Corner=18,MinOpacity=30;

    public AdvisorForm(AdvisorHub hub,AdvisorSession session){
        this.hub=hub;this.session=session;
        Text="LLM出牌建議";FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;TopMost=true;StartPosition=FormStartPosition.Manual;
        AutoScaleMode=AutoScaleMode.Dpi;Font=new Font("Microsoft JhengHei UI",10);KeyPreview=true;
        Opacity=lastOpacity/100.0;BackColor=Color.FromArgb(22,24,30);ForeColor=Color.Gainsboro;
        // The minimum width keeps the three buttons on one row and the title beside the slider.
        Size=new Size(440,640);MinimumSize=new Size(360,360);Padding=new Padding(Band);chosen=lastSize;
        log.BackColor=BackColor;log.ForeColor=ForeColor;
        input.BackColor=Color.FromArgb(36,39,48);input.ForeColor=Color.White;
        status.ForeColor=Color.FromArgb(150,160,175);status.Font=new Font(Font.FontFamily,9);
        foreach(var b in new[]{close,next,view,send,smaller,larger}){b.FlatAppearance.BorderColor=Color.FromArgb(70,76,90);b.BackColor=Color.FromArgb(44,48,60);b.ForeColor=ForeColor;}
        var head=new Panel{Dock=DockStyle.Top,Height=34,BackColor=Color.FromArgb(34,37,46)};
        // Docked from the right: the close button, the opacity slider, then the two text size buttons; the title takes
        // the rest.
        head.Controls.Add(title);head.Controls.Add(smaller);head.Controls.Add(larger);head.Controls.Add(fade);head.Controls.Add(close);
        smaller.Click+=(s,e)=>{SetText(TextSize(lastText,-1));ActiveControl=input;};
        larger.Click+=(s,e)=>{SetText(TextSize(lastText,1));ActiveControl=input;};
        tips.SetToolTip(smaller,"縮小文字");tips.SetToolTip(larger,"放大文字");
        SetText(lastText);
        title.AutoEllipsis=true;
        fade.BackColor=head.BackColor;fade.Value=lastOpacity;
        fade.ValueChanged+=(s,e)=>{lastOpacity=fade.Value;Opacity=fade.Value/100.0;};
        tips.SetToolTip(fade,"不透明度");
        status.SizeChanged+=(s,e)=>FitStatus();
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=40,FlowDirection=FlowDirection.RightToLeft,Padding=new Padding(4,2,4,2)};
        foreach(var b in new[]{send,next,view}){b.Size=new Size(b==send?80:104,32);buttons.Controls.Add(b);}
        var bottom=new Panel{Dock=DockStyle.Bottom,Height=118,Padding=new Padding(8,4,8,0)};
        var box=new Panel{Dock=DockStyle.Fill};box.Controls.Add(input);
        bottom.Controls.Add(box);bottom.Controls.Add(buttons);
        var body=new Panel{Dock=DockStyle.Fill,Padding=new Padding(8,4,4,4)};body.Controls.Add(log);
        Controls.Add(body);Controls.Add(bottom);Controls.Add(status);Controls.Add(head);
        close.Click+=(s,e)=>Toggle();
        // While a question is out the same button cancels it. It does nothing in the first moments after it changed its
        // role, either way: a double click on "送出" would otherwise cancel what it just sent, and one on "取消" (or a
        // click that lands as the answer comes in) would send the draft in the box. After a click on either button the
        // keyboard is back in the input box, so a space or Enter typed next does not press the button again. Enter
        // only ever sends.
        send.Click+=(s,e)=>{
            if(!session.Busy){if((DateTime.UtcNow-idleSince).TotalMilliseconds>=CancelAfterMs)Send(input.Text);}
            else if((DateTime.UtcNow-session.AskedAt).TotalMilliseconds>=CancelAfterMs)hub.Cancel(session);
            ActiveControl=input;
        };
        next.Click+=(s,e)=>{Send(AdvisorPrompt.NextMove);ActiveControl=input;};
        view.Click+=(s,e)=>ShowInjected();
        input.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Enter && !e.Shift){e.SuppressKeyPress=true;Send(input.Text);}};
        // The system's own move loop, as for a caption: it holds the mouse until release, and WM_MOVING keeps the panel
        // inside the game. The log and the input box keep their own selection and scrolling.
        foreach(var part in new Control[]{this,head,title,status,body,bottom,buttons})part.MouseDown+=(s,e)=>{
            if(e.Button!=MouseButtons.Left)return;
            ReleaseCapture();SendMessage(Handle,WM_NCLBUTTONDOWN,(IntPtr)HTCAPTION,IntPtr.Zero);
        };
        timer.Tick+=(s,e)=>Follow();
        Append("在對局中按F9開關這個視窗。每次提問都會自動附上目前的公開局面、時間軸與你的牌組；LLM只提供建議，不會操作遊戲。"+
            "每次提問最多等"+AdvisorHub.TimeoutMs/60000+"分鐘，等待中可以按「取消」。"+
            "視窗可以拖曳移動，拖曳邊緣可調整大小，標題列的滑桿調整不透明度，「A-」「A+」調整文字大小。"+
            "同一局不會中途更換接入方式、模型與思考程度；設定的變更最晚從下一局生效。對局結束時，未設定存放資料夾就刪除本局的對話紀錄；設定了資料夾則可繼續問到下一局開始，再存檔。");
        ShowState();
    }
    Font textFont;
    void SetText(int points){
        lastText=points;
        // Only the font made here is disposed: before this, the boxes show a font they share with other controls.
        var old=textFont;
        log.Font=input.Font=textFont=new Font(Font.FontFamily,points);
        if(old!=null)old.Dispose();
        smaller.Enabled=points>MinText;larger.Enabled=points<MaxText;
    }
    protected override bool ShowWithoutActivation{get{return true;}}
    protected override CreateParams CreateParams{get{var p=base.CreateParams;p.ExStyle|=0x80;return p;}}  // WS_EX_TOOLWINDOW: not in Alt+Tab
    protected override void OnKeyDown(KeyEventArgs e){
        if(e.KeyCode==Keys.F9){e.Handled=true;Toggle();return;}
        base.OnKeyDown(e);
    }
    protected override void Dispose(bool disposing){if(disposing){timer.Dispose();tips.Dispose();if(game!=null)game.Dispose();if(textFont!=null)textFont.Dispose();}base.Dispose(disposing);}
    // A dialog or message box of the launcher (the settings, the update notes, an error) disables every window of this
    // thread while it is open, this panel included: clicks on it then only sound the system's error beep, and the panel
    // over the game looks frozen though the dialog waits behind the game. The panel belongs to the game's screen, not to
    // the launcher's dialogs, so it takes itself out of that: disabled from outside, it enables itself again.
    internal bool Clickable{get{return IsWindowEnabled(Handle);}}
    protected override void WndProc(ref Message m){
        if(m.Msg==WM_ENABLE && m.WParam==IntPtr.Zero){base.WndProc(ref m);EnableWindow(Handle,true);return;}
        if(m.Msg==WM_NCHITTEST){
            // The rim resizes: the system then runs the resize itself, as for a window with a sizing border.
            long at=m.LParam.ToInt64();
            int hit=Grip(PointToClient(new Point((short)(at&0xFFFF),(short)((at>>16)&0xFFFF))),ClientSize,Band,Corner);
            if(hit!=0){m.Result=(IntPtr)hit;return;}
        }
        else if(m.Msg==WM_ENTERSIZEMOVE){dragging=true;dragFrom=Size;}
        else if(m.Msg==WM_EXITSIZEMOVE){
            dragging=false;
            // A resize sets the size the panel keeps from now on.
            if(Size!=dragFrom)lastSize=chosen=Size;
            Rectangle c;if(GameClient(out c))lastSpot=spot=Spot(Location,Size,c);
        }
        else if(m.Msg==WM_SIZING){
            Rectangle c;
            if(GameClient(out c)){
                var r=(RECT)Marshal.PtrToStructure(m.LParam,typeof(RECT));
                var to=Sized(Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom),m.WParam.ToInt32(),c,MinimumSize);
                r.Left=to.Left;r.Top=to.Top;r.Right=to.Right;r.Bottom=to.Bottom;
                Marshal.StructureToPtr(r,m.LParam,false);
                m.Result=(IntPtr)1;return;
            }
        }
        else if(m.Msg==WM_MOVING){
            Rectangle c;
            if(GameClient(out c)){
                var r=(RECT)Marshal.PtrToStructure(m.LParam,typeof(RECT));
                var size=new Size(r.Right-r.Left,r.Bottom-r.Top);
                var at=Reachable(Inside(new Point(r.Left,r.Top),size,c),size,c,Screen.FromRectangle(c).Bounds);
                r.Left=at.X;r.Top=at.Y;r.Right=at.X+size.Width;r.Bottom=at.Y+size.Height;
                Marshal.StructureToPtr(r,m.LParam,false);
                m.Result=(IntPtr)1;return;
            }
        }
        base.WndProc(ref m);
    }

    public void Toggle(){
        wanted=!wanted;
        if(wanted){timer.Start();Follow();}
        else{timer.Stop();Hide();}
    }
    internal const string NewDuelNote="── 新的對局 ──";
    public void NewDuel(){Append(NewDuelNote);ShowState();}
    // The duel's conversation was saved or deleted: the log goes with it, and only the note stays.
    public void Cleared(string note){previewAt=-1;log.Clear();Append(note);ShowState();}
    public void Note(string text){Append(text);ShowState();}
    public void ShowState(){
        var s=session.Latest;
        string state=session.Closed?"對局已結束；下一局開始後可再提問":
            session.Kept?(s==null?"對局已結束；沒有收到這一局的局面，下一局開始後可再提問":
                session.Asked?"對局已結束，可以繼續問這一局；下一局開始時存檔":"對局已結束，可以繼續問這一局；有提問才會存檔"):
            session.Ended?"對局已結束，等待最後一個回答…":
            s==null?"等待遊戲送出局面…":AdvisorPrompt.Label(s)+"｜更新於"+s.Received.ToString("HH:mm:ss");
        string model=session.Model.Length>0?"本局使用 "+session.Model+(session.Unavailable!=null?"（無法使用）":""):"本局未設定LLM";
        // A line of its own while a question is out: how long it has run, how long it may, and the way out.
        string ask=session.Busy?Environment.NewLine+"思考中… "+(int)(DateTime.UtcNow-session.AskedAt).TotalSeconds+"秒（最多等"+AdvisorHub.TimeoutMs/60000+"分鐘，可按「取消」）":"";
        // A settings change shows here and waits for the next duel.
        string current=hub.RouteName();
        string change=current==session.Model?"":Environment.NewLine+"設定已變更為"+(current.Length>0?current:"停用")+"，下一局生效";
        status.Text=state+Environment.NewLine+model+ask+change;
        FitStatus();
        bool open=AdvisorHub.CanAsk(session);
        // The moment the button stops cancelling; a click in the first moments after it sends nothing (send.Click).
        if(wasBusy && !session.Busy)idleSince=DateTime.UtcNow;
        wasBusy=session.Busy;
        send.Enabled=open || session.Busy;  // while a question is out, the button cancels it
        next.Enabled=open && !session.Ended;  // "the next move" means nothing once the duel is over
        send.Text=session.Busy?"取消":"送出";
    }
    // The status line is as tall as its text: a line more while a question is out, and more lines where the panel is
    // narrow. The log below takes what is left.
    void FitStatus(){
        int h=status.GetPreferredSize(new Size(status.Width,0)).Height+4;
        if(h>4 && status.Height!=h)status.Height=h;
    }
    public void ShowAnswer(string answer,string error,string used,string stats=null){
        if(answer!=null)Append((used.Length>0?"建議（"+used+"）：":"建議：")+answer.Trim()+(stats==null?"":Environment.NewLine+stats));
        else if(error!=null)Append("（無法取得建議）"+error);
        ShowState();
    }
    // The text of an answer still being written (a route that streams). It stands at the end of the log and is
    // replaced by each newer one; anything else added to the log, the finished answer first of all, removes it.
    internal const string PreviewNote="（回答產生中…）";
    int previewAt=-1;
    public void Preview(string text){
        DropPreview();
        if(text==null || text.Trim().Length==0)return;
        int at=log.TextLength;
        Append(PreviewNote+Environment.NewLine+text.Trim());
        previewAt=at;
    }
    void DropPreview(){
        if(previewAt<0)return;
        int at=Math.Min(previewAt,log.TextLength);
        previewAt=-1;
        log.Select(at,log.TextLength-at);log.SelectedText="";
    }
    void Send(string question){
        if(question==null || question.Trim().Length==0 || !hub.Ask(session,question))return;
        Append("你："+question.Trim());
        if(question==input.Text)input.Clear();
        ShowState();
    }
    void Append(string text){
        DropPreview();
        if(log.TextLength>0)log.AppendText(Environment.NewLine+Environment.NewLine);
        log.AppendText(text.Replace("\r\n","\n").Replace("\n",Environment.NewLine));
    }
    // What the next question would carry, exactly as AdvisorPrompt.Compose builds it.
    bool viewing;  // the window below is open: the panel stays usable beside it, so the button must not open a second
    void ShowInjected(){
        if(viewing)return;
        string system,prompt;
        AdvisorPrompt.Compose(session.Latest,session.Ended,session.History,"（你的下一個問題）",out system,out prompt);
        using(var f=new Form{Text="每次提問附上的內容",StartPosition=FormStartPosition.CenterScreen,Size=new Size(760,720),
            Font=new Font("Microsoft JhengHei UI",9),TopMost=true,ShowInTaskbar=false}){
            var t=new TextBox{Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false,Dock=DockStyle.Fill,
                Text=("[system]\n"+system+"\n\n[prompt]\n"+prompt).Replace("\r\n","\n").Replace("\n",Environment.NewLine)};
            f.Controls.Add(t);
            viewing=true;
            try{f.ShowDialog(this);}finally{viewing=false;}
        }
    }
    // Every 500 ms while wanted: follow the game window; hide while the game is minimized or another program is in front.
    void Follow(){
        if(session.Busy)ShowState();
        if(!GameRunning()){hub.Forget(session);return;}
        Rectangle c;
        bool front=Front();
        if(!GameClient(out c) || IsIconic(game.MainWindowHandle) || !front){if(Visible && !ContainsFocus)Hide();return;}
        if(!placed){
            placed=true;fitted=c.Height;natural=Width;
            Size=chosen.HasValue?Within(chosen.Value,c,MinimumSize):new Size(Wide(natural,c.Width,MinimumSize.Width),Fit(c.Height,MinimumSize.Height));
            spot=lastSpot??Spot(Start(Size,c),Size,c);
        }else if(chosen.HasValue){
            // The size the player set stays; a game window smaller than it cuts it down for as long as it is smaller.
            var size=Within(chosen.Value,c,MinimumSize);
            if(!dragging && Size!=size)Size=size;
        }else{
            // The game window was resized: the height follows it, so a smaller window keeps the input box and the buttons
            // inside the game, and the spot places the panel in the new area.
            int h=Refit(c.Height,fitted,dragging,MinimumSize.Height);
            int w=Wide(natural,c.Width,MinimumSize.Width);
            if(h>0){fitted=c.Height;Size=new Size(w,h);}
            else if(!dragging && Width!=w)Width=w;
        }
        if(!dragging){
            var at=Reachable(At(spot,Size,c),Size,c,Screen.FromRectangle(c).Bounds);
            if(Location!=at)Location=at;
        }
        if(!Visible)Show();
    }
    bool GameRunning(){
        try{
            if(game==null)game=Process.GetProcessById(session.Pid);
            if(game.HasExited)return false;
            game.Refresh();
            return true;
        }catch(ArgumentException){return false;}catch(InvalidOperationException){return false;}
    }
    bool GameClient(out Rectangle client){
        client=Rectangle.Empty;
        if(game==null)return false;
        IntPtr h;
        try{h=game.MainWindowHandle;}catch(InvalidOperationException){return false;}
        RECT r;var origin=new POINT();
        if(h==IntPtr.Zero || !GetClientRect(h,out r) || !ClientToScreen(h,ref origin))return false;
        client=new Rectangle(origin.X,origin.Y,r.Right-r.Left,r.Bottom-r.Top);
        return client.Width>0 && client.Height>0;
    }
    // The game, the launcher or this panel is the foreground window.
    bool Front(){
        uint pid;GetWindowThreadProcessId(GetForegroundWindow(),out pid);
        return pid==(uint)session.Pid || pid==(uint)Process.GetCurrentProcess().Id;
    }
    // Inside the game's client area; top-left aligned where the panel is the larger of the two.
    internal static Point Inside(Point at,Size size,Rectangle c){
        return new Point(Math.Max(c.Left,Math.Min(at.X,c.Right-size.Width)),Math.Max(c.Top,Math.Min(at.Y,c.Bottom-size.Height)));
    }
    // A spot is the panel's place as a share of the free space in the client area: 0 at the left (top) edge, 1 at the
    // right (bottom) edge.
    internal static PointF Spot(Point at,Size size,Rectangle c){
        at=Inside(at,size,c);
        return new PointF(c.Width>size.Width?(float)(at.X-c.Left)/(c.Width-size.Width):0f,
                          c.Height>size.Height?(float)(at.Y-c.Top)/(c.Height-size.Height):0f);
    }
    internal static Point At(PointF spot,Size size,Rectangle c){
        return Inside(new Point(c.Left+(int)Math.Round(spot.X*Math.Max(0,c.Width-size.Width)),
                                c.Top+(int)Math.Round(spot.Y*Math.Max(0,c.Height-size.Height))),size,c);
    }
    // The panel's height for a game client area this tall: four fifths of it, at most 1000, at least the panel's minimum.
    // The default width: as designed, cut to a game window narrower than it, never under the panel's minimum.
    internal static int Wide(int natural,int clientWidth,int minimum){return Math.Max(minimum,Math.Min(natural,clientWidth));}
    internal static int Fit(int clientHeight,int minimum){return Math.Max(minimum,Math.Min(clientHeight-clientHeight/5,1000));}
    // The panel's new height once the client height differs from the one it was fitted to, or 0 to keep the size: the
    // height is unchanged, or a drag is on (the refit waits for the drop).
    internal static int Refit(int clientHeight,int fitted,bool dragging,int minimum){
        return dragging || clientHeight==fitted?0:Fit(clientHeight,minimum);
    }
    // A panel that fits the client area stays where Inside put it. One larger than the area (a client below the panel's
    // minimum size) is moved onto the screen, so its input box and buttons can still be reached.
    internal static Point Reachable(Point at,Size size,Rectangle c,Rectangle screen){
        return size.Width<=c.Width && size.Height<=c.Height?at:Inside(at,size,screen);
    }
    // Where a panel of this size starts: at the left edge of the game's client area, centred vertically.
    internal static Point Start(Size size,Rectangle c){return new Point(c.Left+16,c.Top+Math.Max(8,(c.Height-size.Height)/2));}
    // The size the player set, cut to the game's client area where that is smaller, and never below the minimum.
    internal static Size Within(Size chosen,Rectangle c,Size min){
        return new Size(Math.Max(min.Width,Math.Min(chosen.Width,c.Width)),Math.Max(min.Height,Math.Min(chosen.Height,c.Height)));
    }
    // Which resize handle a point of the panel is on, as the code WM_NCHITTEST answers with, or 0 when it is not on the
    // rim. band: the rim's width. corner: how far along an edge a corner's handle reaches.
    internal static int Grip(Point p,Size size,int band,int corner){
        bool left=p.X<band,right=p.X>=size.Width-band,top=p.Y<band,bottom=p.Y>=size.Height-band;
        if(!(left || right || top || bottom))return 0;
        bool nearLeft=p.X<corner,nearRight=p.X>=size.Width-corner,nearTop=p.Y<corner,nearBottom=p.Y>=size.Height-corner;
        if(top && nearLeft || left && nearTop)return HTTOPLEFT;
        if(top && nearRight || right && nearTop)return HTTOPRIGHT;
        if(bottom && nearLeft || left && nearBottom)return HTBOTTOMLEFT;
        if(bottom && nearRight || right && nearBottom)return HTBOTTOMRIGHT;
        return left?HTLEFT:right?HTRIGHT:top?HTTOP:HTBOTTOM;
    }
    // The rectangle a resize may take (WM_SIZING): the sides being dragged, named by the message's edge code, stop at
    // the game's client area and at the minimum size; the other sides stay where they are.
    internal static Rectangle Sized(Rectangle r,int edge,Rectangle c,Size min){
        int left=r.Left,top=r.Top,right=r.Right,bottom=r.Bottom;
        if(edge==WMSZ_LEFT || edge==WMSZ_TOPLEFT || edge==WMSZ_BOTTOMLEFT)left=Math.Min(Math.Max(left,c.Left),right-min.Width);
        if(edge==WMSZ_RIGHT || edge==WMSZ_TOPRIGHT || edge==WMSZ_BOTTOMRIGHT)right=Math.Max(Math.Min(right,c.Right),left+min.Width);
        if(edge==WMSZ_TOP || edge==WMSZ_TOPLEFT || edge==WMSZ_TOPRIGHT)top=Math.Min(Math.Max(top,c.Top),bottom-min.Height);
        if(edge==WMSZ_BOTTOM || edge==WMSZ_BOTTOMLEFT || edge==WMSZ_BOTTOMRIGHT)bottom=Math.Max(Math.Min(bottom,c.Bottom),top+min.Height);
        return Rectangle.FromLTRB(left,top,right,bottom);
    }
    internal const int CancelAfterMs=700;
    internal const int HTLEFT=10,HTRIGHT=11,HTTOP=12,HTTOPLEFT=13,HTTOPRIGHT=14,HTBOTTOM=15,HTBOTTOMLEFT=16,HTBOTTOMRIGHT=17;
    internal const int WMSZ_LEFT=1,WMSZ_RIGHT=2,WMSZ_TOP=3,WMSZ_TOPLEFT=4,WMSZ_TOPRIGHT=5,WMSZ_BOTTOM=6,WMSZ_BOTTOMLEFT=7,WMSZ_BOTTOMRIGHT=8;
    const int WM_ENABLE=0x0A,WM_NCLBUTTONDOWN=0xA1,HTCAPTION=2,WM_NCHITTEST=0x84,WM_SIZING=0x214,WM_MOVING=0x216,WM_ENTERSIZEMOVE=0x231,WM_EXITSIZEMOVE=0x232;
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr window,bool enable);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window,int message,IntPtr wParam,IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct RECT{public int Left,Top,Right,Bottom;}
    [StructLayout(LayoutKind.Sequential)] struct POINT{public int X,Y;}
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window,out RECT rect);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window,ref POINT point);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint processId);
}
