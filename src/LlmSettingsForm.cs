using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Lobby dialog for the LLM duel agent: which route, which model, the thinking level (a choice where the route offers
// one, LlmRoute.Efforts), and the API key (kept with DPAPI, never shown again)
// or, on the ChatGPT route, the player's own ChatGPT sign-in (kept in chatgpt.json; see LlmChatGpt.cs). The ChatGPT
// controls follow the SIWC UI guidelines: a black "Continue with ChatGPT" button (shown without the logo), "Using
// ChatGPT plan" with a "Manage usage" link near the model, and a one-time notice on the first sign-in with plan use.
// It also holds where each duel's advice conversation goes when the duel ends: a folder, or nowhere (deleted).
sealed class LlmSettingsForm : Form {
    const string Off="停用", AddAccount="新增ChatGPT帳號…", SignInText="Continue with ChatGPT";
    readonly LlmSettings settings;
    readonly string profile;
    readonly ComboBox route=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList};
    readonly ComboBox model=new ComboBox{DropDownStyle=ComboBoxStyle.DropDown};
    readonly TextBox key=new TextBox{UseSystemPasswordChar=true};
    readonly ComboBox account=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList};
    // The thinking level, in a row of its own: a choice on a route that offers one (LlmRoute.Efforts); elsewhere the box
    // is disabled and says what holds instead. effortState, beside it, says what the level costs.
    readonly ComboBox effort=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList};
    readonly Label keyLabel=new Label{Text="API key"}, keyState=new Label{AutoSize=false}, planState=new Label{AutoSize=false},
        note=new Label{AutoSize=false}, result=new Label{AutoSize=false}, effortState=new Label{AutoSize=false};
    readonly Button forget=new Button{Text="刪除已存key"}, test=new Button{Text="測試連線"}, save=new Button{Text="儲存"}, cancel=new Button{Text="取消",DialogResult=DialogResult.Cancel};
    readonly Button signIn=new Button{Text=SignInText,BackColor=Color.Black,ForeColor=Color.White,FlatStyle=FlatStyle.Flat}, signOut=new Button{Text="登出"};
    readonly LinkLabel usage=new LinkLabel{Text="管理用量"};
    // Shown in place of the "forget the key" button when the route's program (LlmRoute.Locate) is not installed.
    readonly LinkLabel install=new LinkLabel{Text="前往官方安裝頁"};
    readonly CheckBox keep=new CheckBox{Text="存到資料夾（結束後可再問）"};
    readonly Button pick=new Button{Text="選擇資料夾…"};
    readonly Label folderState=new Label{AutoSize=false};
    string folder;
    readonly Dictionary<string,string> edited=new Dictionary<string,string>(), editedEffort=new Dictionary<string,string>();
    LlmRoute shown;
    bool busy, filling, antigravityAgreed;
    CancellationTokenSource signing;
    int modelRequest;
    public LlmSettingsForm(LlmSettings settings,string problem){
        this.settings=settings;profile=Path.GetDirectoryName(settings.FilePath);
        Text="LLM建議設定";AutoScaleMode=AutoScaleMode.Dpi;Font=new Font("Microsoft JhengHei UI",10);
        ClientSize=new Size(480,578);FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=MinimizeBox=false;StartPosition=FormStartPosition.CenterParent;
        Place(new Label{Text="接入方式"},16,17,90,24);Place(route,110,14,354,28);
        Place(new Label{Text="模型"},16,55,90,24);Place(model,110,52,354,28);
        Place(new Label{Text="思考程度"},16,93,90,24);Place(effort,110,90,132,28);Place(effortState,250,86,214,36);
        Place(keyLabel,16,131,90,24);Place(key,110,128,354,28);Place(account,110,128,354,28);
        Place(keyState,110,162,240,40);Place(forget,354,162,110,30);Place(install,354,167,110,22);
        Place(signIn,110,162,200,30);Place(signOut,316,162,70,30);Place(usage,394,167,70,22);Place(planState,110,196,354,24);
        Place(note,16,224,448,130);
        Place(new Label{Text="對話紀錄"},16,363,90,24);Place(keep,110,360,236,28);Place(pick,354,358,110,30);Place(folderState,16,392,448,80);
        Place(result,16,476,448,48);
        Place(test,16,530,120,34);Place(save,254,530,100,34);Place(cancel,364,530,100,34);
        keyState.ForeColor=planState.ForeColor=note.ForeColor=folderState.ForeColor=effortState.ForeColor=SystemColors.GrayText;
        effortState.Font=new Font(Font.FontFamily,9);
        folder=settings.Transcripts;keep.Checked=folder.Length>0;
        keep.CheckedChanged+=(s,e)=>{if(keep.Checked && folder.Length==0 && !PickFolder())keep.Checked=false;ShowFolder();};
        pick.Click+=(s,e)=>{if(PickFolder())keep.Checked=true;ShowFolder();};
        ShowFolder();
        signIn.FlatAppearance.BorderColor=Color.Black;
        AcceptButton=save;CancelButton=cancel;
        route.Items.Add(Off);route.Items.AddRange(LlmRoutes.All);
        var current=LlmRoutes.Find(settings.Route);
        route.SelectedItem=current==null?(object)Off:current;
        route.SelectedIndexChanged+=(s,e)=>ShowRoute();
        account.SelectedIndexChanged+=(s,e)=>PickAccount();
        effort.SelectedIndexChanged+=(s,e)=>ShowEffort();
        install.LinkClicked+=(s,e)=>{if(shown!=null && shown.InstallUrl!=null)Browse(shown.InstallUrl);};
        // Coming back from the browser or an installer: look for the program again.
        Activated+=(s,e)=>ShowCli();
        model.TextChanged+=(s,e)=>ShowEffort();
        forget.Click+=(s,e)=>Forget();
        test.Click+=async (s,e)=>await Test();
        signIn.Click+=async (s,e)=>await SignIn();
        signOut.Click+=async (s,e)=>await SignOut();
        usage.LinkClicked+=(s,e)=>Browse(LlmChatGpt.UsageUrl);
        save.Click+=(s,e)=>Save();
        // A pending sign-in is cancelled first; the dialog closes once it has stopped.
        FormClosing+=(s,e)=>{if(busy){e.Cancel=true;if(signing!=null)signing.Cancel();}};
        ShowRoute();
        if(!string.IsNullOrEmpty(problem))result.Text="注意："+problem;
    }
    void Place(Control c,int x,int y,int w,int h){c.SetBounds(x,y,w,h);Controls.Add(c);}
    LlmRoute Selected{get{return route.SelectedItem as LlmRoute;}}
    bool OnChatGpt{get{return shown!=null && shown.Id==LlmChatGpt.Route;}}
    bool OnLevels{get{return shown!=null && shown.Efforts!=null;}}
    void ShowRoute(){
        if(shown!=null)edited[shown.Id]=ModelText();
        if(OnLevels)editedEffort[shown.Id]=EffortText();
        var r=Selected;shown=r;
        model.Items.Clear();key.Text="";result.Text="";modelRequest++;
        key.Visible=forget.Visible=keyState.Visible=!OnChatGpt;
        account.Visible=signIn.Visible=signOut.Visible=usage.Visible=planState.Visible=OnChatGpt;
        keyLabel.Text=OnChatGpt?"帳號":"API key";
        model.Enabled=key.Enabled=test.Enabled=r!=null;
        effort.Items.Clear();effort.Enabled=OnLevels && !busy;
        if(r==null){
            model.Text="";
            keyState.Text="";forget.Enabled=false;effortState.Text="";install.Visible=false;
            note.Text="LLM建議尚未設定。選擇接入方式後，在對局中按F9開啟建議視窗。接入方式與模型的變更最晚從下一局生效。";
            return;
        }
        model.Items.AddRange(r.Models);
        string m;model.Text=edited.TryGetValue(r.Id,out m) && m.Length>0?m:settings.Model(r.Id);
        key.Enabled=r.NeedsKey;forget.Enabled=r.NeedsKey && settings.HasKey(r.Id);
        keyState.Text=!r.NeedsKey?"這個接入方式不需要API key。":settings.HasKey(r.Id)?"已儲存API key（以Windows帳戶加密）；留白表示不變更。":"尚未儲存API key。";
        ShowCli();
        if(OnLevels){
            foreach(var level in r.Efforts)effort.Items.Add(new EffortItem(level,level==r.Efforts[0]));
            string chosen;if(!editedEffort.TryGetValue(r.Id,out chosen))chosen=settings.Effort(r.Id);
            effort.SelectedItem=effort.Items.OfType<EffortItem>().FirstOrDefault(i=>i.Level==chosen)??effort.Items[0];
        }else{
            // No choice on this route: the disabled box says what holds instead.
            effort.Items.Add("（無）");effort.SelectedIndex=0;
        }
        ShowEffort();
        note.Text=r.Note+Environment.NewLine+"對局中按F9開關建議視窗。每次提問會附上目前的公開局面、時間軸與你的牌組，看不到對手的手牌與牌組；LLM只提供建議，不會操作遊戲。"+
            "每次提問最多等"+AdvisorHub.TimeoutMs/60000+"分鐘，等待中可以取消。啟動器需保持開啟；"+
            // "At the latest": the duel of a game that has not opened the window yet takes the settings at its first F9.
            (OnLevels?"接入方式、模型與思考程度":"接入方式與模型")+"的變更最晚從下一局生效。";
        if(OnChatGpt)ShowAccounts(null,true);
    }
    // A route that runs a program on this computer: whether it is installed, and the link to its install page when
    // it is not. The other routes keep their API key line.
    void ShowCli(){
        var r=shown;
        bool cli=r!=null && r.Locate!=null,missing=cli && r.Locate()==null;
        install.Visible=missing;
        if(!cli)return;
        forget.Visible=!missing;
        keyState.Text=CliNote(r,missing);
    }
    internal static string CliNote(LlmRoute r,bool missing){
        return missing?"找不到"+r.Cli+"。請先安裝並登入一次。":"已找到"+r.Cli+"。這個接入方式不需要API key。";
    }
    sealed class EffortItem {
        public readonly string Level;
        readonly string display;
        public EffortItem(string level,bool standard){Level=level;display=standard?level+"（預設）":level;}
        public override string ToString(){return display;}
    }
    // The chosen thinking level, else the route's default.
    string EffortText(){
        var item=effort.SelectedItem as EffortItem;
        return item!=null?item.Level:OnLevels?shown.Efforts[0]:null;
    }
    // Beside the level: what the chosen one costs in waiting and in API charges or plan usage, or why the route has no
    // choice. Two short lines; the longest wait is in the note below.
    void ShowEffort(){
        // An Antigravity model name the level is not added to: the box is disabled and the line says so.
        bool applies=shown==null || !OnLevels || LlmRoutes.LevelApplies(shown,ModelText());
        effort.Enabled=OnLevels && !busy && applies;
        effortState.Text=shown==null?"":applies?EffortNote(shown,EffortText()):"這個模型名稱不套用思考程度（不在清單中，也不以等級結尾）。";
    }
    internal static string EffortNote(LlmRoute r,string level){
        if(r.Efforts==null)return "這個接入方式沒有可選的等級。";
        string cost=r.NeedsKey?"API費用":r.Id==LlmChatGpt.Route?"ChatGPT方案額度":r.Id==LlmAntigravity.Route?"Antigravity額度":"Claude方案額度";
        if(level==r.Efforts[0])return "預設。等級越高，回覆越慢，也越耗用"+cost+"。";
        if(level=="max")return "比"+r.Efforts[0]+"慢、更耗額度；曾有一次超過10分鐘仍未回答。";
        return "回覆通常比"+r.Efforts[0]+"慢，也更耗用"+cost+"。";
    }
    // The model id to use: the slug of a model from the account's list, or what the player typed.
    string ModelText(){
        string text=model.Text.Trim();
        var item=model.Items.OfType<ModelItem>().FirstOrDefault(i=>i.ToString()==text);
        return item==null?text:item.Slug;
    }
    // The key typed in the box, else the one saved for this route.
    string KeyFor(LlmRoute r){
        string typed=key.Text.Trim();
        return typed.Length>0?typed:settings.Key(r.Id);
    }
    bool Check(LlmRoute r,out string error){
        error=null;
        if(!LlmProviders.ValidModel(ModelText()))error="模型名稱只能使用英數字與 . _ : -。";
        else if(r.NeedsKey && key.Text.Trim().Length>0 && !LlmProviders.ValidKey(key.Text.Trim()))error="API key格式不正確（請確認沒有多貼空白或其他字元）。";
        else if(r.NeedsKey && KeyFor(r)==null)error="請輸入API key。";
        else if(r.Id==LlmChatGpt.Route)error=AccountProblem(Chosen);
        // A level the chosen model does not have (LlmProviders.EffortProblem) is turned down here, before a duel meets it.
        if(error==null && r.Efforts!=null)error=LlmProviders.EffortProblem(r.Id,ModelText(),EffortText());
        return error==null;
    }
    // Why the ChatGPT route cannot be saved or tested with this account, or null when it can. The account shown is
    // tested as it is, and becomes the one in use when the dialog is saved; a signed-out account, the add item or an
    // unreadable chatgpt.json leaves none to use. Signed in without the plan scope, every question would fail:
    // LlmChatGpt.AccessToken hands out no token.
    internal static string AccountProblem(ChatGptAccount a){
        if(a==null || !a.SignedIn)return "請先選擇已登入的ChatGPT帳號。";
        return a.Plan?null:"這個ChatGPT帳號未授權使用ChatGPT方案，請先按"+SignInText+"重新授權。";
    }
    void Forget(){
        var r=Selected;if(r==null)return;
        try{settings.RemoveKey(r.Id);}catch(Exception ex){result.Text="無法刪除API key："+ex.Message;return;}
        ShowRoute();result.Text="已刪除這個接入方式儲存的API key。";
    }
    void Save(){
        var r=Selected;string error;
        if(r!=null && !Check(r,out error)){result.Text=error;return;}
        if(keep.Checked && !Directory.Exists(folder)){result.Text="找不到存放對話紀錄的資料夾，請重新選擇。";return;}
        if(!AntigravityAllowed(r))return;
        // The account shown becomes the one in use only now; Cancel leaves the one that was (the player's decision,
        // 2026-12-11). First, so that the route is never saved with another account than the one shown: a switch that
        // fails saves nothing, and settings that cannot be saved put the account back.
        bool switched=false;string before=null,now=null;
        if(r!=null && r.Id==LlmChatGpt.Route){
            now=Chosen.ClientId;
            try{before=LlmChatGpt.SetActive(profile,now);switched=true;}
            catch(Exception ex){result.Text="無法切換ChatGPT帳號，設定沒有儲存："+Describe(ex);ShowAccounts(null,false);return;}
        }
        // One step: a key that cannot be encrypted or a file that cannot be written leaves the settings as they were.
        try{
            settings.Change(s=>{
                s.Transcripts=keep.Checked?folder:"";
                s.Route=r==null?"":r.Id;
                if(r==null)return;
                s.SetModel(r.Id,ModelText());
                if(r.Efforts!=null)s.SetEffort(r.Id,EffortText());
                if(r.NeedsKey && key.Text.Trim().Length>0)s.SetKey(r.Id,key.Text.Trim());
            });
        }catch(Exception ex){
            string undone="";
            if(switched){try{LlmChatGpt.SetActive(profile,before,false,now);}catch(Exception){undone="ChatGPT帳號已切換，無法改回。";}}
            result.Text="無法儲存設定："+ex.Message+undone;return;
        }
        DialogResult=DialogResult.OK;
    }
    // The terms risk falls on the player's own Antigravity access, so its first use, by a connection test or by saving
    // the route, asks for consent first; a yes holds for this dialog. The route already saved was consented to.
    bool AntigravityAllowed(LlmRoute r){
        if(r==null || r.Id!=LlmAntigravity.Route || settings.Route==LlmAntigravity.Route || antigravityAgreed)return true;
        return antigravityAgreed=AntigravityNotice();
    }
    // The folder for duel transcripts; true when the player picked one.
    bool PickFolder(){
        using(var d=new FolderBrowserDialog{Description="選擇存放LLM對話紀錄的資料夾",ShowNewFolderButton=true}){
            if(folder.Length>0 && Directory.Exists(folder))d.SelectedPath=folder;
            if(d.ShowDialog(this)!=DialogResult.OK || d.SelectedPath.Length==0)return false;
            folder=d.SelectedPath;
            return true;
        }
    }
    void ShowFolder(){
        // Kept: a duel's conversation stays open for questions after its end and is written when the next duel starts.
        // The fallback is told here: a failed save at the game's or launcher's exit closes the window with its note.
        folderState.Text=keep.Checked?"下一局開始時存到："+folder+Environment.NewLine+"無法寫入時改存到"+Short(AdvisorRecord.FallbackFolder(profile))+"。":
            "不存放：每局結束時刪除該局的問答與局面資料。";
    }
    // A path under the local application data folder, written with %LOCALAPPDATA% to keep it short.
    static string Short(string path){
        string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\');
        return path.StartsWith(local+"\\",StringComparison.OrdinalIgnoreCase)?"%LOCALAPPDATA%"+path.Substring(local.Length):path;
    }
    void Busy(bool on){
        busy=on;
        test.Enabled=save.Enabled=cancel.Enabled=route.Enabled=account.Enabled=signIn.Enabled=!on;
        effort.Enabled=!on && OnLevels && LlmRoutes.LevelApplies(shown,ModelText());  // stays disabled without a choice
        var r=Selected;
        if(!on)test.Enabled=r!=null;
        forget.Enabled=!on && r!=null && r.NeedsKey && settings.HasKey(r.Id);
        ShowAccount();
    }
    async Task Test(){
        var r=Selected;string error;
        if(r==null)return;
        if(!Check(r,out error)){result.Text=error;return;}
        if(!AntigravityAllowed(r))return;
        string m=ModelText(),k=r.NeedsKey?KeyFor(r):null,level=r.Efforts!=null?EffortText():null;
        string who=r.Id==LlmChatGpt.Route?Chosen.ClientId:null;
        Busy(true);
        result.Text="正在測試，請稍候…";
        var clock=Stopwatch.StartNew();
        try{
            string reply=await Task.Run(()=>LlmProviders.For(r.Id,m,k,profile,level,who)("Reply with the single word OK.","Connection test.",60000));
            reply=reply.Replace("\r"," ").Replace("\n"," ").Trim();
            result.Text="成功，耗時"+clock.Elapsed.TotalSeconds.ToString("0.0")+"秒。模型回覆："+(reply.Length>60?reply.Substring(0,60)+"…":reply);
        }catch(LlmException ex){
            result.Text="失敗："+ex.Message;
        }catch(Exception ex){
            result.Text="失敗："+ex.GetType().Name;
        }finally{
            Busy(false);
        }
        // A refresh during the test may have rotated or cleared the tokens.
        if(OnChatGpt && shown==r)ShowAccounts(null,false);
    }

    // ---- ChatGPT sign-in ----
    sealed class AccountItem {
        public readonly ChatGptAccount Account;
        public AccountItem(ChatGptAccount account){Account=account;}
        public override string ToString(){
            string name=Account.Email.Length>0?Account.Email:"ChatGPT帳號";
            return !Account.SignedIn?name+"（已登出）":!Account.Plan?name+"（未授權方案）":name;
        }
    }
    sealed class ModelItem {
        public readonly string Slug,Display;
        public ModelItem(string slug,string display){Slug=slug;Display=display;}
        public override string ToString(){return Display==Slug?Slug:Display+"（"+Slug+"）";}
    }
    ChatGptAccount Chosen{get{var i=account.SelectedItem as AccountItem;return i==null?null:i.Account;}}
    static string Describe(Exception ex){return ex is LlmException?ex.Message:ex.GetType().Name+"："+ex.Message;}
    // The account picked in this dialog (its client id; "" for the add item), or null while the one in use is shown.
    string picked;
    internal const string UnreadableNote="原本的ChatGPT登入資料無法解讀，已視為未登入。重新登入時，原檔會改名保留為"+LlmChatGpt.KeptName+"。";
    // Saved registrations with the given one selected, else the one picked in this dialog, else the one in use; the
    // add item when there is none.
    void ShowAccounts(string select,bool models){
        ChatGptState state;
        try{state=LlmChatGpt.Snapshot(profile);if(state.Unreadable)result.Text=UnreadableNote;}
        catch(Exception ex){state=new ChatGptState();result.Text="無法讀取ChatGPT登入資料："+Describe(ex);}
        if(select!=null)picked=select;
        filling=true;
        try{
            account.Items.Clear();
            foreach(var a in state.Accounts)account.Items.Add(new AccountItem(a));
            account.Items.Add(AddAccount);
            string want=picked??state.Active;
            var item=account.Items.OfType<AccountItem>().FirstOrDefault(i=>i.Account.ClientId==want);
            account.SelectedItem=item==null?(object)AddAccount:item;
        }finally{filling=false;}
        ShowAccount();
        if(models)LoadModels();
    }
    void ShowAccount(){
        var a=Chosen;
        signOut.Enabled=!busy && a!=null && a.SignedIn;
        if(a==null)planState.Text="尚未登入ChatGPT。";
        else if(!a.SignedIn)planState.Text="已登出，請按上方按鈕重新登入。";
        else if(!a.Plan)planState.Text="未授權使用ChatGPT方案，請按上方按鈕重新授權。";
        else planState.Text="使用ChatGPT方案："+(a.Email.Length>0?a.Email:"已登入");
    }
    // Choosing an account shows its catalog as the model list and is what a test runs with; it becomes the one the
    // agent uses when the dialog is saved.
    void PickAccount(){
        if(filling)return;
        var a=Chosen;
        picked=a==null?"":a.ClientId;
        // The other account's catalog goes at once: the route's own list stands until this account's list is in, and
        // stays when that fails or comes back empty.
        if(shown!=null){
            string current=ModelText();
            model.Items.Clear();model.Items.AddRange(shown.Models);model.Text=current;
        }
        ShowAccount();
        LoadModels();
    }
    // Replaces the model list with the signed-in account's own catalog; the typed or saved model stays selected.
    async void LoadModels(){
        var a=Chosen;int request=++modelRequest;
        if(a==null || !a.SignedIn || !a.Plan)return;
        List<KeyValuePair<string,string>> list;
        try{list=await Task.Run(()=>LlmChatGpt.Models(profile,15000,a.ClientId));}
        catch(Exception ex){
            if(request!=modelRequest || !OnChatGpt)return;
            result.Text="無法取得模型清單（"+Describe(ex)+"），暫用預設清單。";
            // A fatal error may have signed the account out (an expired or revoked login).
            var fatal=ex as LlmException;
            if(fatal!=null && fatal.Fatal)ShowAccounts(a.ClientId,false);
            return;
        }
        if(request!=modelRequest || !OnChatGpt || list.Count==0)return;
        string current=ModelText();
        model.Items.Clear();
        foreach(var m in list)model.Items.Add(new ModelItem(m.Key,m.Value));
        var match=model.Items.OfType<ModelItem>().FirstOrDefault(i=>i.Slug==current);
        if(match!=null)model.SelectedItem=match;else model.Text=current;
    }
    async Task SignIn(){
        // While a sign-in waits for the browser, this button cancels it.
        if(signing!=null){signing.Cancel();return;}
        var a=Chosen;
        string clientId=a==null?null:a.ClientId;
        // Consent is asked again only to re-enable plan use the player declined before.
        bool consent=a!=null && a.SignedIn && !a.Plan;
        signing=new CancellationTokenSource();var token=signing.Token;
        Busy(true);signIn.Enabled=true;signIn.Text="取消登入";
        result.Text="已在瀏覽器開啟ChatGPT登入頁面，請在瀏覽器完成登入。";
        ChatGptAccount signed=null;
        try{
            signed=await Task.Run(()=>LlmChatGpt.SignIn(profile,clientId,consent,token,false));
            result.Text=signed.Plan?"已登入ChatGPT（"+signed.Email+"）。":
                "已登入ChatGPT，但沒有授權使用ChatGPT方案，LLM建議無法使用這個登入。可再按Continue with ChatGPT重新授權。";
        }catch(OperationCanceledException){result.Text="已取消登入。";}
        catch(Exception ex){result.Text="登入失敗："+Describe(ex);}
        finally{signing.Dispose();signing=null;signIn.Text=SignInText;Busy(false);}
        if(signed==null)return;
        if(OnChatGpt)ShowAccounts(signed.ClientId,true);
        if(signed.Plan){
            bool first;
            try{first=LlmChatGpt.FirstPlanUse(profile);}catch(Exception){first=true;}
            if(first)Welcome();
        }
    }
    async Task SignOut(){
        var a=Chosen;if(a==null || !a.SignedIn)return;
        Busy(true);result.Text="正在登出…";
        try{
            bool revoked=await Task.Run(()=>LlmChatGpt.SignOut(profile,a.ClientId));
            result.Text=revoked?"已登出，並已在ChatGPT撤銷這台電腦的授權。":
                "已在這台電腦登出，但無法確認ChatGPT已撤銷授權；可到ChatGPT設定中中斷YGO-LAN的連線。";
        }catch(Exception ex){result.Text="登出失敗："+Describe(ex);}
        finally{Busy(false);}
        if(OnChatGpt)ShowAccounts(a.ClientId,false);
    }
    // The first sign-in with plan use only: eligible requests use the player's ChatGPT plan, managed in ChatGPT settings.
    void Welcome(){
        using(var f=new Form{Text="ChatGPT方案",FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,
            StartPosition=FormStartPosition.CenterParent,AutoScaleMode=AutoScaleMode.Dpi,Font=Font,ClientSize=new Size(400,190)}){
            var title=new Label{Text="你正在使用ChatGPT方案",Font=new Font(Font,FontStyle.Bold),AutoSize=false};
            var text=new Label{Text="YGO-LAN的LLM建議請求會使用你的ChatGPT方案額度。可在ChatGPT設定中查看與管理用量。",AutoSize=false};
            var ok=new Button{Text="知道了",DialogResult=DialogResult.OK};
            title.SetBounds(20,18,360,28);text.SetBounds(20,54,360,72);ok.SetBounds(150,138,100,34);
            f.Controls.AddRange(new Control[]{title,text,ok});f.AcceptButton=ok;f.CancelButton=ok;
            f.ShowDialog(this);
        }
    }
    // Antigravity's terms (read 2026-12-08, section 6) bar turning it into a raw model proxy for an outside agent loop
    // without defining that line; the tool fencing and its limits are in LlmAntigravity.cs.
    const string AntigravityTerms="Antigravity服務條款第6條禁止把Antigravity改作外部代理迴圈的原始模型代理，但未定義界線。"+
        "LLM建議只在你送出問題時呼叫；若Google判定違規，可能停用你的Antigravity存取（可申訴，不影響Google帳號）。\n\n"+
        "YGO-LAN以權限規則與hook封鎖所有工具並逐次檢查，模型若嘗試使用工具，這次回答會被拒絕。"+
        "你在Antigravity設定的MCP伺服器工具仍可能列在模型可見的工具清單中。\n\n"+
        "每次執行在本機產生的對話紀錄（約600 KB）會在回覆後立即刪除。";
    public bool AntigravityNotice(){
        using(var f=new Form{Text="Antigravity CLI",FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,
            StartPosition=FormStartPosition.CenterParent,AutoScaleMode=AutoScaleMode.Dpi,Font=Font,ClientSize=new Size(440,352)}){
            var title=new Label{Text="使用Antigravity CLI前請確認",Font=new Font(Font,FontStyle.Bold),AutoSize=false};
            var text=new Label{Text=AntigravityTerms,AutoSize=false};
            // Consent needs a deliberate click: focus and Esc go to Cancel.
            var no=new Button{Text="取消",DialogResult=DialogResult.Cancel,TabIndex=0};
            var ok=new Button{Text="我了解，使用",DialogResult=DialogResult.OK,TabIndex=1};
            title.SetBounds(20,16,400,28);text.SetBounds(20,52,400,248);ok.SetBounds(206,306,120,34);no.SetBounds(334,306,86,34);
            f.Controls.AddRange(new Control[]{title,text,no,ok});f.CancelButton=no;
            return f.ShowDialog(this)==DialogResult.OK;
        }
    }
    void Browse(string url){
        try{using(Process.Start(new ProcessStartInfo(url){UseShellExecute=true})){}}
        catch(Exception ex){result.Text="無法開啟瀏覽器："+ex.Message;}
    }
}
