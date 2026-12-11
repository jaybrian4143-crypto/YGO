using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

static class Checks {
    static void Expect(bool ok,string message){if(!ok)throw new InvalidOperationException(message);}
    [STAThread] public static int Main(string[] args){
        if(args.Length==2 && args[0]=="--host-fixture"){
            HostRefreshChannel.Listen(()=>"OK fixture refreshed");
            var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
            File.WriteAllText(args[1],((IPEndPoint)listener.LocalEndpoint).Port.ToString());
            Thread.Sleep(45000);listener.Stop();return 0;
        }
        // A child that never reads its standard input, for the Claude Code time-limit check.
        if(args.Length==1 && args[0]=="--stall-fixture"){Thread.Sleep(30000);return 0;}
        // And one that echoes it, for the same check's normal path.
        if(args.Length==1 && args[0]=="--echo-fixture"){using(var i=Console.OpenStandardInput())using(var o=Console.OpenStandardOutput())i.CopyTo(o);return 0;}
        var output=args[0];
        // This diagnostic writes only to its own isolated fixture.
        string dir=Path.Combine(Path.GetTempPath(),"YGO-LAN-test-"+Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(Path.Combine(dir,"masterduel_Data"));File.WriteAllBytes(Path.Combine(dir,"masterduel.exe"),new byte[0]);
            var engine=Path.Combine(dir,@"masterduel_Data\Plugins\x86_64\duel.dll");Directory.CreateDirectory(Path.GetDirectoryName(engine));
            using(var file=File.Create(engine))file.SetLength(Release.EngineSize);
            Game.Install(dir);
            CheckPveText(dir);
            CheckLlm(dir);
            CheckAdvice(dir);
            CheckRefusals();
            CheckReask();
            CheckLevels(dir);
            CheckGuidance(dir);
            CheckPanel();
            CheckPick(dir);
            CheckChatGpt(dir);
            var client=Path.Combine(Game.Mod(dir),@"Data\ClientData\ClientSettings.json");
            Game.Configure(dir,IPAddress.Loopback,true);var first=File.ReadAllText(client);
            Game.Configure(dir,IPAddress.Loopback,false);
            var guest=File.ReadAllText(client);Expect(first!=guest,"Hosting identity sent to a peer");
            Game.Configure(dir,IPAddress.Loopback,false);Expect(guest==File.ReadAllText(client),"Guest identity changed on reconnect");
            Game.Configure(dir,IPAddress.Loopback,true);Expect(first==File.ReadAllText(client),"Host identity lost");
            var player=Path.Combine(Game.Mod(dir),@"Data\Players\fixture\test.txt");Game.Write(player,new byte[]{9,7,4});
            File.WriteAllText(Path.Combine(Game.Mod(dir),".ygo-lan-version"),"old");Game.Install(dir);
            Expect(first==File.ReadAllText(client) && File.ReadAllBytes(player)[2]==4,"Settings or save overwritten");
            var installed=new Version("1.0.0");
            Expect(ReleaseFeed.Newer("v1.1.0",installed)!=null && ReleaseFeed.Newer("v1.0.0",installed)==null &&
                   ReleaseFeed.Newer("v0.9.0",installed)==null && ReleaseFeed.Newer("v1.1.0-beta",installed)==null,"Release comparison");
            CheckUpdater(dir,args[1]);
            Link.All();
            var target=new Link {IP=IPAddress.Loopback,Index=NetworkInterface.LoopbackInterfaceIndex};
            using(var beacon=new Beacon(target,()=>true,0)){
                var peers=Beacon.Discover(IPAddress.Loopback,beacon.BoundPort);
                Expect(peers.Count==1 && peers[0].Compatible,"Discovery handshake");
                peers[0].Catalog="different";Expect(!peers[0].Compatible,"Catalog mismatch accepted");
            }
            var ip=IPAddress.Parse("10.42.0.17");Expect(Beacon.ParseInvite(Beacon.Invite(ip)).Equals(ip),"Invite roundtrip");
            CheckFirewall();
            HostControls.Check(dir,target);
            File.WriteAllText(output,"PASS install, identity and save retention, catalog hash, release decisions, updater integrity rejection, atomic rollback, UDP handshake, mismatch rejection, invite roundtrip, a firewall check that reads rule addresses in the form Windows stores; host button cancels preparation, stops the fixture process, releases TCP/UDP ports and restores lobby actions; LLM routes keep keys encrypted, refuse an unconfigured route, build and parse the three provider calls, refuse a Claude Code run that offers tools or takes a second turn other than its own single safety retry, refuse an Antigravity run that calls a tool, skips its hooks or leaves strict mode while its hook script denies tools and counts model calls; the advice gateway passes on only well-formed board messages within its size limit, in the order the game sent them, and serves only this user over its pipe, provider calls follow no redirect with their keys and leave no piece of a key in a shortened error, a settings change that cannot be saved changes nothing in memory, a Claude Code run that never reads its input still ends at the time limit and one that does gets its whole input and output, and every question carries the game's latest board after the earlier answers, one question at a time, with a new conversation and a model fixed for each duel, deleted at the duel's end or, with a folder set, kept for questions about the ended duel until the next one and then saved there, and the advice panel stays inside the game area wherever it is dragged; ChatGPT sign-in builds the PKCE request, accepts only this attempt's callback and a valid ID token, keeps tokens encrypted and owner-only behind a lock other sessions honour, refreshes without handing out a token that lost the plan or its time, shows no unknown token endpoint error, signs out, falls back to another callback port and bounds its connections safely, reads the event stream only to its end and within a size limit, and classifies plan errors.");return 0;
        }catch(Exception ex){File.WriteAllText(output,"FAIL "+ex.ToString());return 1;}
        finally{if(Directory.Exists(dir))Directory.Delete(dir,true);}
    }
    // The launcher's first firewall pass (Firewall.Script without $apply) against stand-ins for the network cmdlets.
    // Windows keeps a rule's remote addresses as 26.0.0.0/255.0.0.0 and a single address without /32; compared as stored
    // they never matched the routes, so every host start asked for UAC. A route missing from the rule still counts.
    static void CheckFirewall(){
        Func<string,int> check=remote=>{
            string code="$apply=$false\n"+
                "function Get-NetIPAddress{[pscustomobject]@{InterfaceAlias='VPN'}}\n"+
                "function Get-NetRoute{'26.0.0.0/8','26.255.255.255/32','26.1.2.3/32' | ForEach-Object {[pscustomobject]@{DestinationPrefix=$_}}}\n"+
                "function Get-NetFirewallRule{[pscustomobject]@{Enabled='True'}}\n"+
                "function Get-NetFirewallAddressFilter{[pscustomobject]@{RemoteAddress=@("+remote+")}}\n"+
                "function netsh.exe{'http://26.1.2.3:4989/ S-1-5-21-0'}\n"+
                Firewall.Script("26.1.2.3","7","S-1-5-21-0");
            var info=new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -EncodedCommand "+Convert.ToBase64String(Encoding.Unicode.GetBytes(code))){UseShellExecute=false,CreateNoWindow=true};
            using(var p=System.Diagnostics.Process.Start(info)){
                bool done=p.WaitForExit(30000);
                if(!done)p.Kill();
                Expect(done,"Firewall check did not finish");
                return p.ExitCode;
            }
        };
        Expect(check("'26.0.0.0/255.0.0.0','26.255.255.255','26.1.2.3'")==0,"Firewall rule in the form Windows stores read as changed");
        Expect(check("'26.0.0.0/255.0.0.0','26.1.2.3'")==2,"Firewall rule without one of the routes read as current");
    }
    static void CheckPveText(string dir){
        var asm=Assembly.Load(File.ReadAllBytes(Path.Combine(Game.Mod(dir),"YgoMasterClient.exe")));
        var type=asm.GetType("YgoMasterClient.PveText",true);
        const BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
        var configured=new Dictionary<string,object>{{"CustomTextDeckEditClearDeck","keep"}};
        type.GetMethod("Apply",flags).Invoke(null,new object[]{configured,"Text/ClientSettings.en.json"});
        Expect(Equals(configured["CustomTextDuelStarterStartingPlayer"],"先攻玩家") &&
               Equals(configured["CustomTextRandom"],"隨機") && Equals(configured["CustomTextDeckEditClearDeck"],"keep"),"PvE language scope");
        int count=0;
        foreach(var t in asm.GetTypes().Where(e=>e.IsEnum && new[]{"DuelType","DuelCpuParam","DuelLimitedType"}.Contains(e.Name))){
            var display=type.GetMethod("Label",flags).MakeGenericMethod(t);
            var value=type.GetMethod("Value",flags).MakeGenericMethod(t);
            foreach(var raw in Enum.GetNames(t)){
                var label=(string)display.Invoke(null,new object[]{raw});
                Expect(label!=raw && Equals(value.Invoke(null,new object[]{label}),raw),"PvE setting round trip: "+t.Name+"."+raw);
                count++;
            }
        }
        Expect(count>30,"Missing PvE option families");
        foreach(string raw in new[]{"Random","Default","P1's duel field","P2's duel field","3","BGM_DUEL_NORMAL_03"}){
            var label=type.GetMethod("MusicLabel",flags).Invoke(null,new object[]{raw});
            Expect(Equals(type.GetMethod("MusicValue",flags).Invoke(null,new object[]{label}),raw),"Music preset changed: "+raw);
        }
        var custom=new Dictionary<string,object>{{"CustomTextRandom","my translation"}};
        type.GetMethod("Apply",flags).Invoke(null,new object[]{custom,"Text/custom.json"});
        Expect(custom.Count==1 && Equals(custom["CustomTextRandom"],"my translation"),"Custom language file overwritten");
        Console.WriteLine("PvE options: "+count+" round trips");
    }
    static bool Throws(Action run,bool fatal,string contains){
        try{run();}catch(LlmException e){return e.Fatal==fatal && (contains==null || e.Message.Contains(contains));}
        return false;
    }
    static LlmException Thrown(Action run){
        try{run();}catch(LlmException e){return e;}
        return null;
    }
    // An answer a model's safety check stopped: what each route tells the player, and which routes mark it as worth
    // asking once more (the two Claude routes).
    static void CheckRefusals(){
        const string stopped="安全機制中止";
        Func<int,string,LlmProviders.HttpReply> reply=(status,body)=>new LlmProviders.HttpReply{Status=status,Body=body};
        // Claude API: the kind of stop is named where the API gives one; its category can be null.
        var named=Thrown(()=>LlmProviders.AnthropicReply(reply(200,"{\"content\":[],\"stop_reason\":\"refusal\",\"stop_details\":{\"type\":\"refusal\",\"category\":\"cyber\",\"explanation\":\"x\"}}")));
        var unnamed=Thrown(()=>LlmProviders.AnthropicReply(reply(200,"{\"content\":[],\"stop_reason\":\"refusal\",\"stop_details\":{\"type\":\"refusal\",\"category\":null,\"explanation\":null}}")));
        Expect(named!=null && named.Refused && !named.Fatal && named.Message.Contains(stopped) && named.Message.Contains("（類別：cyber）") &&
               unnamed!=null && unnamed.Refused && unnamed.Message.Contains(stopped) && !unnamed.Message.Contains("類別"),"Claude API refusal");
        // The category is the service's text and reaches the window and a transcript: only a plain identifier is shown.
        Expect(LlmProviders.RefusalText("X","reasoning_extraction").Contains("（類別：reasoning_extraction）") && !LlmProviders.RefusalText("X","a\nb <c>").Contains("類別") &&
               !LlmProviders.RefusalText("X",new string('x',41)).Contains("類別") && !LlmProviders.RefusalText("X",null).Contains("類別"),"Refusal category shown as it came");
        // A key the service echoes is still cut out of a refusal, and the refusal stays one.
        var echoed=Thrown(()=>LlmProviders.Scrubbed("sk-fixture-key-0123456789",(sys,p,t)=>{throw new LlmException("stopped sk-fixture-key-0123456789",false,true);})("S","P",1000));
        Expect(echoed!=null && echoed.Refused && !echoed.Message.Contains("sk-fixture"),"A scrubbed refusal lost its mark or kept the key");
        // Claude Code: the refused run of 2026-12-09 (replay run 01). Its own retry was stopped too: the result is an
        // error that stops on a refusal, and the second assistant message names the kind. The launcher's words replace
        // the CLI's English text.
        const string init="{\"type\":\"system\",\"subtype\":\"init\",\"tools\":[],\"mcp_servers\":[]}\n";
        const string retry="{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"stopped\"}]},\"isSynthetic\":true,\"refusal_retry\":true}\n";
        string refusedRun=init+"{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"a\"}]}}\n"+retry+
            "{\"type\":\"assistant\",\"message\":{\"content\":[],\"stop_reason\":\"refusal\",\"stop_details\":{\"type\":\"refusal\",\"category\":\"reasoning_extraction\",\"explanation\":\"x\"}}}\n"+
            "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":true,\"stop_reason\":\"refusal\",\"terminal_reason\":\"api_error\",\"num_turns\":2,\"safety_stops\":2,"+
            "\"result\":\"API Error: Opus 5.5's safeguards flagged this message (https://www.anthropic.com/legal/aup).\"}\n";
        var code=Thrown(()=>LlmClaudeCode.Reply(refusedRun,""));
        Expect(code!=null && code.Refused && !code.Fatal && code.Message.Contains(stopped) && code.Message.Contains("（類別：reasoning_extraction）") && !code.Message.Contains("API Error"),
               "Claude Code refusal: "+(code==null?"none":code.Message));
        // Any other failed run keeps the CLI's own words and is not asked again.
        var other=Thrown(()=>LlmClaudeCode.Reply(init+"{\"type\":\"result\",\"is_error\":true,\"stop_reason\":null,\"num_turns\":1,\"result\":\"API Error: 529 overloaded\"}\n",""));
        Expect(other!=null && !other.Refused && other.Message.Contains("Claude Code回報錯誤") && other.Message.Contains("529"),"Claude Code error read as a refusal");
        // OpenAI: a content filter stop, the model's own refusal in place of an answer, and a policy code that arrives
        // as HTTP 403 (which would otherwise read as a problem with the key). None is asked again by the launcher.
        var filtered=Thrown(()=>LlmProviders.OpenAIReply(reply(200,"{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"content_filter\"},\"output\":[]}")));
        var declined=Thrown(()=>LlmProviders.OpenAIReply(reply(200,"{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"refusal\",\"refusal\":\"I can't help\\nwith that.\"}]}]}")));
        var policy=Thrown(()=>LlmProviders.OpenAIReply(reply(403,"{\"error\":{\"message\":\"blocked\",\"code\":\"bio_policy\"}}")));
        Expect(filtered!=null && !filtered.Refused && !filtered.Fatal && filtered.Message.Contains(stopped) && filtered.Message.EndsWith(LlmProviders.Rephrase),"OpenAI content filter stop");
        Expect(declined!=null && !declined.Refused && !declined.Fatal && declined.Message.Contains("沒有回答") && declined.Message.Contains("I can't help with that.") &&
               declined.Message.EndsWith(LlmProviders.Rephrase),"OpenAI refusal part: "+(declined==null?"none":declined.Message));
        // The model's words pass the key scrub before the launcher's sentences follow them: a word like "risk-based" at
        // their end (the scrub's pattern runs to the next whitespace) must not take those sentences with it.
        var worded=Thrown(()=>LlmProviders.Scrubbed("sk-fixture-key-0123456789",(sys,p,t)=>LlmProviders.OpenAIReply(
            reply(200,"{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"refusal\",\"refusal\":\"That request is risk-based\"}]}]}"),
            "sk-fixture-key-0123456789"))("S","P",1000));
        Expect(worded!=null && worded.Message.Contains("That request is") && !worded.Message.Contains("sk-based") &&
               worded.Message.EndsWith("。設定沒有問題。"+LlmProviders.Rephrase),"OpenAI refusal words took the sentences after them: "+(worded==null?"none":worded.Message));
        Expect(policy!=null && !policy.Refused && !policy.Fatal && policy.Message.Contains(stopped) && policy.Message.Contains("bio_policy") && !policy.Message.Contains("API key"),
               "OpenAI policy block read as a bad key");
        Expect(Throws(()=>LlmProviders.OpenAIReply(reply(403,"{\"error\":{\"message\":\"no\",\"code\":\"forbidden\"}}")),true,"API key"),"OpenAI 403 without a policy code");
        // Gemini: the content-check codes of its error object; another 400 code stays a setup problem.
        var unsafeInput=Thrown(()=>LlmProviders.GeminiReply(reply(400,"{\"error\":{\"code\":\"safety\",\"message\":\"blocked\"}}")));
        Expect(unsafeInput!=null && !unsafeInput.Refused && !unsafeInput.Fatal && unsafeInput.Message.Contains(stopped) && unsafeInput.Message.Contains("（類別：safety）") &&
               unsafeInput.Message.EndsWith(LlmProviders.Rephrase),"Gemini content block");
        Expect(Throws(()=>LlmProviders.GeminiReply(reply(400,"{\"error\":{\"code\":\"invalid_request\",\"message\":\"bad\"}}")),true,"HTTP 400") &&
               Throws(()=>LlmProviders.GeminiReply(reply(400,"{\"error\":{\"code\":400,\"status\":\"INVALID_ARGUMENT\",\"message\":\"bad\"}}")),true,"HTTP 400"),"Gemini 400 read as a content block");
        // ChatGPT route: the same three, through its event stream and its error table.
        Func<string,LlmProviders.HttpReply> stream=json=>reply(200,"data: "+json+"\n\n");
        var planDeclined=Thrown(()=>LlmChatGpt.Reply(stream("{\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"refusal\",\"refusal\":\"No.\"}]}]}}")));
        // The model's words are scrubbed whole, before they are cut to length: no piece of a token cut in two is left.
        var planEchoed=Thrown(()=>LlmChatGpt.Reply(stream("{\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"refusal\",\"refusal\":\""+
            new string('x',190)+" at-fixture-straddle-0123456789\"}]}]}}"),"at-fixture-straddle-0123456789"));
        Expect(planEchoed!=null && !planEchoed.Message.Contains("at-fixtur"),"A declined ChatGPT reply kept a piece of the access token");
        var planFiltered=Thrown(()=>LlmChatGpt.Reply(stream("{\"type\":\"response.incomplete\",\"response\":{\"incomplete_details\":{\"reason\":\"content_filter\"}}}")));
        var planPolicy=LlmChatGpt.Classify(403,"invalid_prompt","","flagged");
        Expect(planDeclined!=null && !planDeclined.Refused && planDeclined.Message.Contains("沒有回答") && planDeclined.Message.Contains("No.") &&
               planFiltered!=null && !planFiltered.Refused && planFiltered.Message.Contains(stopped) &&
               !planPolicy.Refused && !planPolicy.Fatal && planPolicy.Message.Contains(stopped) && planPolicy.Message.Contains("invalid_prompt"),"ChatGPT route refusal");
        Expect(LlmChatGpt.Classify(403,"","","no").Fatal && Throws(()=>LlmChatGpt.Reply(stream("{\"type\":\"response.incomplete\",\"response\":{\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}")),false,"max_output_tokens"),
               "ChatGPT 403 or cut-off reply read as a refusal");
        Console.WriteLine("LLM refusal checks passed");
    }
    // Thinking levels on the three API key routes, the ChatGPT plan route and Antigravity: medium, high and xhigh, the
    // first by default, and no request field that asks for a fast mode.
    // The install guidance for the two routes that run a program on this computer, and the window that shows what
    // changed after an update.
    static void CheckGuidance(string dir){
        LlmRoute cc=LlmRoutes.Find("claude-code"),agy=LlmRoutes.Find(LlmAntigravity.Route);
        Expect(cc.Locate!=null && cc.InstallUrl=="https://code.claude.com/docs/en/setup" && agy.Locate!=null && agy.InstallUrl=="https://antigravity.google/download/" &&
               LlmRoutes.All.Where(r=>r!=cc && r!=agy).All(r=>r.Locate==null && r.InstallUrl==null && r.Cli==null),"Install page of a route that runs a program");
        Expect(LlmSettingsForm.CliNote(cc,true).StartsWith("找不到Claude Code") && LlmSettingsForm.CliNote(agy,true).Contains("agy.exe") &&
               LlmSettingsForm.CliNote(cc,false).StartsWith("已找到"),"Settings line for a missing program");
        // The reason of a failed question is scrubbed of paths before it is recorded: the install page's address stays.
        foreach(string url in new[]{LlmClaudeCode.InstallUrl,LlmAntigravity.InstallUrl})
            Expect(LlmAntigravity.Scrub("找不到程式。請到官方安裝頁安裝並先登入一次："+url).EndsWith(url),"Install page lost from a recorded failure: "+url);
        var notes=WhatsNew.Parse("# title\nintro\n## 1.0.9\n- nine\n\n## 1.0.10\n- ten\n- more\n## 1.0.8\n- eight\n");
        Expect(notes.Count==3 && notes[0].Version==new Version("1.0.10") && notes[0].Text=="- ten"+Environment.NewLine+"- more" && notes[2].Text=="- eight","Update notes parsed: "+notes.Count);
        Func<string,string,bool,string> pending=(current,seen,ran)=>string.Join(",",WhatsNew.Pending(notes,new Version(current),seen==null?null:new Version(seen),ran).Select(e=>e.Version.ToString()).ToArray());
        // A first install shows nothing; an update shows every section since the one seen, never one of a later version;
        // a PC updated from a version without this window shows the current section only.
        Expect(pending("1.0.10",null,false)=="" && pending("1.0.10","1.0.8",true)=="1.0.10,1.0.9" && pending("1.0.9","1.0.8",true)=="1.0.9" &&
               pending("1.0.9","1.0.9",true)=="" && pending("1.0.9",null,true)=="1.0.9","Update notes to show: "+pending("1.0.10","1.0.8",true));
        string profile=Path.Combine(dir,"whatsnew");
        Expect(WhatsNew.Seen(profile)==null && !WhatsNew.RanBefore(profile,new Version("1.0.9")),"Update notes state of a new profile");
        Directory.CreateDirectory(Path.Combine(profile,"updates","1.0.9"));
        Expect(!WhatsNew.RanBefore(profile,new Version("1.0.9")),"The current version's own folder counted as an earlier version");
        Directory.CreateDirectory(Path.Combine(profile,"updates","1.0.8"));
        // An older launcher that updated on its very first start left its folder, but nobody has played here yet.
        Expect(!WhatsNew.RanBefore(profile,new Version("1.0.9")),"A first start that updated at once counted as earlier use");
        File.WriteAllText(Path.Combine(profile,"game-dir"),"x");
        // With the game folder saved, only a folder of an older version counts: here are 1.0.8 and 1.0.9 alone.
        Expect(!WhatsNew.RanBefore(profile,new Version("1.0.8")),"A folder of the same or a newer version counted as an earlier version");
        WhatsNew.Mark(profile,new Version("1.0.9"));
        Expect(WhatsNew.RanBefore(profile,new Version("1.0.9")) && WhatsNew.Seen(profile)==new Version("1.0.9"),"Update notes state not kept");
        // The launcher carries the notes, with a section for the version it is built as.
        Expect(WhatsNew.Parse(WhatsNew.Notes()).Any(e=>e.Version==new Version(Release.Version) && e.Text.Length>0),"No update notes for this version in the launcher");
        Expect(WhatsNew.Compose(notes.Take(2).ToList()).StartsWith("v1.0.10"+Environment.NewLine+"- ten"),"Update notes text");
    }
    static void CheckLevels(string dir){
        var s=new LlmSettings(Path.Combine(dir,"llm-api-levels")){Route="openai"};
        Expect(s.Effort("anthropic")=="medium" && s.Effort("openai")=="medium" && s.Effort("gemini")=="medium" &&
               s.Effort(LlmChatGpt.Route)=="medium" && s.Effort(LlmAntigravity.Route)=="medium","API default thinking level");
        // A level the route does not offer (the subscription route's max, the old low) is not taken.
        s.SetEffort("openai","xhigh");s.SetEffort("anthropic","max");s.SetEffort("gemini","low");
        Expect(s.Effort("openai")=="xhigh" && s.Effort("anthropic")=="medium" && s.Effort("gemini")=="medium" &&
               LlmRoutes.Label(s)=="OpenAI API · gpt-6.2-astra · 思考程度xhigh","API thinking level choice: "+LlmRoutes.Label(s));
        Expect(LlmRoutes.ApiEffort("max")=="medium" && LlmRoutes.ApiEffort(null)=="medium" && LlmRoutes.ApiEffort("high")=="high","API thinking level fallback");
        foreach(var level in LlmRoutes.ApiEfforts){
            var claude=LlmJson.Parse(LlmProviders.AnthropicBody("claude-opus-5-5","R","S",level));
            var openai=LlmJson.Parse(LlmProviders.OpenAIBody("gpt-6.2-astra","R","S",level));
            var gemini=LlmJson.Parse(LlmProviders.GeminiBody("gemini-4-hydrogen","R","S",level));
            // Claude: fast mode is the request's speed field. OpenAI: service_tier left out means the project's own
            // setting, so the standard tier is named. Gemini: service_tier left out is the standard tier.
            Expect(Equals(LlmJson.Obj(claude,"output_config")["effort"],level) && !claude.ContainsKey("speed") && !claude.ContainsKey("thinking") && !claude.ContainsKey("service_tier") &&
                   Equals(LlmJson.Obj(openai,"reasoning")["effort"],level) && Equals(openai["service_tier"],"default") &&
                   Equals(LlmJson.Obj(gemini,"generation_config")["thinking_level"],level) && !gemini.ContainsKey("service_tier"),"API request at thinking level "+level);
        }
        // The ChatGPT plan route: the chosen level, medium when none or an unknown one is given, never a tier.
        Func<string,object> planLevel=level=>LlmJson.Obj(LlmJson.Parse(LlmChatGpt.Body("gpt-6.2-sol","R","S",level)),"reasoning")["effort"];
        var plan=LlmJson.Parse(LlmChatGpt.Body("gpt-6.2-sol","R","S"));
        Expect(Equals(LlmJson.Obj(plan,"reasoning")["effort"],"medium") && !plan.ContainsKey("service_tier") &&
               LlmRoutes.ApiEfforts.All(l=>Equals(planLevel(l),l)) && Equals(planLevel("low"),"medium"),"ChatGPT plan request level or tier");
        Expect(Throws(()=>LlmChatGpt.Reply(new LlmProviders.HttpReply{Status=400,Body="{\"error\":{\"code\":\"subscription_sharing_unsupported_capability\",\"param\":\"reasoning.effort\"}}"}),true,"調低思考程度"),
               "A level the ChatGPT plan turns down gives no advice");
        // Antigravity: the level is the end of the model name agy is given.
        Expect(LlmAntigravity.Slug("gemini-4-hydrogen","medium")=="gemini-4-hydrogen-medium" && LlmAntigravity.Slug("gemini-4-hydrogen-low","xhigh")=="gemini-4-hydrogen-xhigh" &&
               LlmAntigravity.Slug("typed-model-low","high")=="typed-model-high" && LlmAntigravity.Slug("gemini-pro-orchestrator","high")=="gemini-pro-orchestrator" &&
               LlmAntigravity.Family("gemini-4-hydrogen-low")=="gemini-4-hydrogen" && LlmAntigravity.Family("typed-model-low")=="typed-model-low","Antigravity model name for a level");
        var saved=new LlmSettings(Path.Combine(dir,"llm-agy-levels")){Route=LlmAntigravity.Route};
        saved.SetModel(LlmAntigravity.Route,"claude-opus-5-5-low");saved.SetEffort(LlmAntigravity.Route,"high");
        Expect(saved.Model(LlmAntigravity.Route)=="claude-opus-5-5" && LlmRoutes.Label(saved).EndsWith("claude-opus-5-5 · 思考程度high"),"Antigravity saved model: "+LlmRoutes.Label(saved));
        // A setting saved before the level became a choice: the level in the name is kept when still offered, and it
        // is the name agy gets; the old low becomes medium.
        var old=new LlmSettings(Path.Combine(dir,"llm-agy-old")){Route=LlmAntigravity.Route};
        old.SetModel(LlmAntigravity.Route,"gemini-4-hydrogen-high");
        Expect(old.Effort(LlmAntigravity.Route)=="high" && LlmAntigravity.Slug(old.Model(LlmAntigravity.Route),old.Effort(LlmAntigravity.Route))=="gemini-4-hydrogen-high",
               "Antigravity level of an older setting lost: "+old.Effort(LlmAntigravity.Route));
        old.SetModel(LlmAntigravity.Route,"gemini-4-hydrogen-low");
        Expect(old.Effort(LlmAntigravity.Route)=="medium","Antigravity old low level kept");
        old.SetEffort(LlmAntigravity.Route,"xhigh");old.SetModel(LlmAntigravity.Route,"gemini-4-hydrogen-high");
        Expect(old.Effort(LlmAntigravity.Route)=="xhigh","Antigravity saved level overridden by the model name");
        // A name the level is not added to shows no level.
        old.SetModel(LlmAntigravity.Route,"gemini-pro-orchestrator");
        Expect(!LlmRoutes.LevelApplies(LlmRoutes.Find(LlmAntigravity.Route),"gemini-pro-orchestrator") && LlmRoutes.Label(old).EndsWith("gemini-pro-orchestrator") &&
               LlmRoutes.LevelApplies(LlmRoutes.Find(LlmAntigravity.Route),"gemini-4-neon") && LlmRoutes.LevelApplies(LlmRoutes.Find("openai"),"typed") &&
               LlmRoutes.LevelApplies(LlmRoutes.Find(LlmAntigravity.Route),"typed-model-medium") && LlmRoutes.LevelApplies(LlmRoutes.Find(LlmAntigravity.Route),"typed-model-high"),
               "Antigravity level shown for a name it is not added to: "+LlmRoutes.Label(old));
        Expect(LlmProviders.EffortProblem(LlmAntigravity.Route,"claude-opus-5-5","xhigh")!=null && LlmProviders.EffortProblem(LlmAntigravity.Route,"gemini-4-carbon-low","xhigh")!=null &&
               LlmProviders.EffortProblem(LlmAntigravity.Route,"gemini-4-neon","xhigh")==null && LlmProviders.EffortProblem(LlmAntigravity.Route,"claude-opus-5-5","high")==null &&
               Throws(()=>LlmProviders.For(LlmAntigravity.Route,"claude-sonnet-5-5",null,null,"xhigh"),true,"最高是high"),"Antigravity xhigh on a model that stops at high");
        // Gemini: xhigh only on the models that have it; a model the player typed goes to the API as it is.
        Expect(LlmProviders.EffortProblem("gemini","gemini-4-carbon","xhigh")!=null && LlmProviders.EffortProblem("gemini","gemini-3.8-flash","xhigh")!=null &&
               LlmProviders.EffortProblem("gemini","gemini-4-carbon","high")==null && LlmProviders.EffortProblem("gemini","gemini-4-hydrogen","xhigh")==null &&
               LlmProviders.EffortProblem("gemini","gemini-4-neon","xhigh")==null && LlmProviders.EffortProblem("gemini","gemini-typed-by-player","xhigh")==null &&
               LlmProviders.EffortProblem("openai","gemini-4-carbon","xhigh")==null,"Gemini thinking level rule");
        Expect(Throws(()=>LlmProviders.For("gemini","gemini-4-carbon","AIzaFixture0123456789abcdefghij",null,"xhigh"),true,"最高是high") &&
               LlmProviders.For("gemini","gemini-4-carbon","AIzaFixture0123456789abcdefghij",null,"high")!=null &&
               LlmProviders.For("gemini","gemini-4-hydrogen","AIzaFixture0123456789abcdefghij",null,"xhigh")!=null,"Gemini xhigh on a model that stops at high");
        // The settings dialog's line beside the level: what it costs, or why there is no choice.
        LlmRoute api=LlmRoutes.Find("openai"),sub=LlmRoutes.Find("claude-code");
        Expect(LlmSettingsForm.EffortNote(api,"medium").StartsWith("預設") && LlmSettingsForm.EffortNote(api,"xhigh").Contains("API費用") &&
               LlmSettingsForm.EffortNote(sub,"high").Contains("Claude方案額度") && LlmSettingsForm.EffortNote(sub,"max").Contains("10分鐘") &&
               LlmSettingsForm.EffortNote(LlmRoutes.Find(LlmChatGpt.Route),"high").Contains("ChatGPT方案額度") &&
               LlmSettingsForm.EffortNote(LlmRoutes.Find(LlmAntigravity.Route),"xhigh").Contains("Antigravity額度") &&
               LlmRoutes.All.All(r=>r.Efforts!=null && r.Efforts[0]=="medium"),"Thinking level note");
        Console.WriteLine("LLM thinking level checks passed");
    }
    // The advice panel's own geometry: where it starts, the size the player set, and the rim that resizes it.
    static void CheckPanel(){
        Func<int,int,System.Drawing.Point> xy=(x,y)=>new System.Drawing.Point(x,y);
        Func<int,int,System.Drawing.Size> wh=(w,h)=>new System.Drawing.Size(w,h);
        Func<int,int,int,int,System.Drawing.Rectangle> ltrb=System.Drawing.Rectangle.FromLTRB;
        var area=new System.Drawing.Rectangle(100,50,1280,720);var min=wh(360,360);
        // It starts at the left edge of the game's client area, centred vertically; taller than the area, at its top.
        Expect(AdvisorForm.Start(wh(440,576),area)==xy(116,122) && AdvisorForm.Start(wh(440,800),area)==xy(116,58) &&
               AdvisorForm.Spot(AdvisorForm.Start(wh(440,576),area),wh(440,576),area).X<0.05f,"Advice panel start");
        // The size the player set stays, is cut to a smaller game window, and never goes below the minimum.
        Expect(AdvisorForm.Within(wh(500,600),area,min)==wh(500,600) && AdvisorForm.Within(wh(1500,900),area,min)==wh(1280,720) &&
               AdvisorForm.Within(wh(500,600),new System.Drawing.Rectangle(0,0,300,200),min)==min,"Advice panel size the player set");
        // The rim: 6 pixels at each edge; a corner's handle reaches 18 pixels along both of its edges; no handle inside.
        Expect(AdvisorForm.TextSize(10,1)==11 && AdvisorForm.TextSize(AdvisorForm.MaxText,1)==AdvisorForm.MaxText &&
               AdvisorForm.TextSize(AdvisorForm.MinText,-1)==AdvisorForm.MinText,"Advice panel text size limits");
        Func<int,int,int> grip=(x,y)=>AdvisorForm.Grip(xy(x,y),wh(440,600),6,18);
        Expect(grip(200,300)==0 && grip(6,300)==0 && grip(433,300)==0 && grip(200,6)==0 && grip(200,593)==0,"Advice panel resize handle inside the rim");
        Expect(grip(5,300)==AdvisorForm.HTLEFT && grip(434,300)==AdvisorForm.HTRIGHT && grip(200,0)==AdvisorForm.HTTOP && grip(200,599)==AdvisorForm.HTBOTTOM &&
               grip(0,0)==AdvisorForm.HTTOPLEFT && grip(17,3)==AdvisorForm.HTTOPLEFT && grip(18,3)==AdvisorForm.HTTOP && grip(3,17)==AdvisorForm.HTTOPLEFT && grip(3,18)==AdvisorForm.HTLEFT &&
               grip(437,10)==AdvisorForm.HTTOPRIGHT && grip(3,590)==AdvisorForm.HTBOTTOMLEFT && grip(439,599)==AdvisorForm.HTBOTTOMRIGHT && grip(425,597)==AdvisorForm.HTBOTTOMRIGHT,
               "Advice panel resize handles");
        // A resize stops at the game's client area and at the minimum size; a side that is not dragged stays.
        Expect(AdvisorForm.Sized(ltrb(200,100,1500,676),AdvisorForm.WMSZ_RIGHT,area,min)==ltrb(200,100,1380,676) &&
               AdvisorForm.Sized(ltrb(40,100,640,676),AdvisorForm.WMSZ_LEFT,area,min)==ltrb(100,100,640,676) &&
               AdvisorForm.Sized(ltrb(500,100,640,676),AdvisorForm.WMSZ_LEFT,area,min)==ltrb(280,100,640,676) &&
               AdvisorForm.Sized(ltrb(200,100,1500,900),AdvisorForm.WMSZ_BOTTOMRIGHT,area,min)==ltrb(200,100,1380,770) &&
               AdvisorForm.Sized(ltrb(200,10,640,676),AdvisorForm.WMSZ_TOP,area,min)==ltrb(200,50,640,676) &&
               AdvisorForm.Sized(ltrb(200,100,640,300),AdvisorForm.WMSZ_BOTTOM,area,min)==ltrb(200,100,640,460) &&
               AdvisorForm.Sized(ltrb(200,100,1500,676),AdvisorForm.WMSZ_TOP,area,min)==ltrb(200,100,1500,676),"Advice panel resize limits");
        // The send button cancels while a question is out, and does nothing in the first moments after it changed its
        // role: a double click on "送出" must not cancel what it sent, and one on "取消" must not send the draft in the
        // box. After a click the keyboard is in the input box, so a key typed next cannot press the button. The window
        // is never shown; the clicks are the button's own Click event.
        int pid=System.Diagnostics.Process.GetCurrentProcess().Id;
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>{SpinWait.SpinUntil(()=>LlmCall.Cancelled,5000);throw LlmCall.Stopped();},()=>"R-B")){
            var session=hub.Session(pid);
            using(var form=new AdvisorForm(hub,session)){
                session.Form=form;
                Func<string,System.Reflection.FieldInfo> part=name=>typeof(AdvisorForm).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance);
                var send=(System.Windows.Forms.Button)part("send").GetValue(form);var input=(System.Windows.Forms.TextBox)part("input").GetValue(form);
                Action click=()=>typeof(System.Windows.Forms.Button).GetMethod("OnClick",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(send,new object[]{EventArgs.Empty});
                hub.Snapshot(new AdvisorSnapshot{Pid=pid,Seat=0,Turn=1,Phase=1,MyTurn=true,Duel="b1",Deck="DECK-B",Situation="BOARD-B",Received=DateTime.Now});
                input.Text="QUESTION-B";click();
                bool sent=session.Busy && input.Text.Length==0 && form.ActiveControl==input;
                click();  // the second click of a double click on "送出"
                bool kept=session.Busy;
                session.AskedAt=DateTime.UtcNow.AddSeconds(-5);  // past its first moments as a cancel button
                input.Text="DRAFT-B";click();click();  // a double click on "取消"
                Expect(sent && kept && !session.Busy && input.Text=="DRAFT-B" && form.ActiveControl==input && session.Record.Count==1 &&
                       session.Record[0].Error==LlmCall.CancelledText,"Send button right after it changed its role");
                part("idleSince").SetValue(form,DateTime.UtcNow.AddSeconds(-5));  // past its first moments as a send button
                click();
                Expect(session.Busy && input.Text.Length==0,"Send button still off after its first moments");
            }
        }
        Console.WriteLine("LLM advice panel checks passed");
    }
    // One read of the settings gives a duel both its label and its answerer (AdvisorPick): read apart, the window could
    // name one route while another answers.
    static void CheckPick(string dir){
        var unset=AdvisorPick.From(new LlmSettings(Path.Combine(dir,"llm-pick-none")));
        var keyless=AdvisorPick.From(new LlmSettings(Path.Combine(dir,"llm-pick-keyless")){Route="anthropic"});
        var usable=AdvisorPick.From(new LlmSettings(Path.Combine(dir,"llm-pick-code")){Route="claude-code"});
        Expect(unset.Ask==null && unset.Label=="" && unset.Problem!=null && unset.Problem.Contains("尚未設定") &&
               keyless.Ask==null && keyless.Label.Length>0 && keyless.Problem!=null && keyless.Problem.Contains("API key") &&
               usable.Ask!=null && usable.Problem==null && usable.Label.Length>0,"A duel's route from one read of the settings");
        // The hub asks for it once per duel and takes both from that answer; a route that cannot answer keeps its label.
        int gamePid=System.Diagnostics.Process.GetCurrentProcess().Id,reads=0;
        Func<string,AdvisorSnapshot> board=duel=>new AdvisorSnapshot{Pid=gamePid,Seat=0,Turn=1,Phase=1,MyTurn=true,Duel=duel,Deck="DECK-P",Situation="BOARD-"+duel,Received=DateTime.Now};
        using(var hub=new AdvisorHub(new InlineContext(),null,()=>"R-NOW",null,null,()=>{
                int read=++reads;
                return read==1?new AdvisorPick{Label="LABEL-1",Ask=(sys,p,t)=>"ANSWER-1"}:new AdvisorPick{Label="LABEL-"+read,Problem="PROBLEM-"+read+"。"};
            })){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("p1"));
            Expect(hub.Ask(session,"QUESTION-P1") && SpinWait.SpinUntil(()=>!session.Busy,5000) && reads==1 && session.Model=="LABEL-1" &&
                   session.Record.Count==1 && session.Record[0].Answer=="ANSWER-1","A duel's label and answerer from two reads");
            hub.Snapshot(board("p2"));
            Expect(hub.Ask(session,"QUESTION-P2") && SpinWait.SpinUntil(()=>!session.Busy,5000) && reads==2 && session.Model=="LABEL-2" &&
                   session.Unavailable=="PROBLEM-2。" && session.Record.Count==1 && session.Record[0].Error!=null && session.Record[0].Error.StartsWith("PROBLEM-2。"),
                   "A route that cannot answer lost its label or its reason");
        }
        Console.WriteLine("LLM route pick checks passed");
    }
    // The hub asks a refused question once more by itself, and only then.
    static void CheckReask(){
        int gamePid=System.Diagnostics.Process.GetCurrentProcess().Id;
        Func<string,AdvisorSnapshot> board=duel=>new AdvisorSnapshot{Pid=gamePid,Seat=0,Turn=3,Phase=2,MyTurn=true,Duel=duel,Deck="DECK-Q",Situation="BOARD-"+duel,Received=DateTime.Now};
        Func<string,LlmException> refusal=text=>new LlmException(text,false,true);
        // script: what each attempt does (its number from 1, what it was sent, its time limit). The result: how many
        // attempts were made, and the one exchange on record as "A:" with its answer or "E:" with its reason.
        Func<Func<int,string,int,string>,Tuple<int,string>> asked=script=>{
            int attempts=0;
            using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>script(Interlocked.Increment(ref attempts),sys+"|"+p,t),()=>"R-Q")){
                var session=hub.Session(gamePid);
                hub.Snapshot(board("q1"));
                Expect(hub.Ask(session,"QUESTION-Q") && SpinWait.SpinUntil(()=>!session.Busy,5000),"Re-ask fixture question");
                // Read before the hub goes: its Dispose closes the conversation and clears the record.
                Expect(session.Record.Count==1 && session.History.Count==(session.Record[0].Answer!=null?1:0),"Re-ask fixture record");
                return Tuple.Create(attempts,session.Record[0].Answer!=null?"A:"+session.Record[0].Answer:"E:"+session.Record[0].Error);
            }
        };
        // A stop on the first attempt: asked once more with the same content and no more time than is left. The first
        // attempt takes at least 100 ms by its own clock, started after the hub's, so the time left is that much short
        // of the whole limit; a second attempt given the whole limit again fails here.
        var seen=new List<string>();int secondLimit=0;
        var again=asked((n,content,limit)=>{
            lock(seen)seen.Add(content);
            if(n==1){
                var spent=System.Diagnostics.Stopwatch.StartNew();
                while(spent.ElapsedMilliseconds<100)Thread.Sleep(10);
                throw refusal("STOPPED-1。");
            }
            secondLimit=limit;return "ANSWER-2";
        });
        Expect(again.Item1==2 && again.Item2=="A:ANSWER-2" && seen.Count==2 && seen[0]==seen[1] && secondLimit>0 && secondLimit<=AdvisorHub.TimeoutMs-100,
               "Refused question not asked once more within the time left: "+again+" limit "+secondLimit);
        // Stopped twice: no third attempt; the player reads that it was asked again, and what to do next.
        var twice=asked((n,content,limit)=>{throw refusal("STOPPED-"+n+"。");});
        Expect(twice.Item1==2 && twice.Item2=="E:STOPPED-2。已自動重問一次，仍被中止。"+AdvisorHub.AskAgainHint,"Second refusal: "+twice);
        // Another failure of the second attempt is reported with what came before it.
        var failedAgain=asked((n,content,limit)=>{if(n==1)throw refusal("STOPPED-1。");throw new LlmException("TIMEOUT-2。",false);});
        Expect(failedAgain.Item1==2 && failedAgain.Item2.StartsWith("E:第一次被模型的安全機制中止") && failedAgain.Item2.EndsWith("TIMEOUT-2。"),"Failure of the second attempt: "+failedAgain);
        // A failure that is not a refusal is not asked again.
        var plain=asked((n,content,limit)=>{throw new LlmException("PLAIN-1。",false);});
        Expect(plain.Item1==1 && plain.Item2=="E:PLAIN-1。","A plain failure was asked again: "+plain);
        // Not after a cancel, and not with too little of the time limit left.
        Expect(AdvisorHub.CanReask(AdvisorHub.ReaskMinMs,false) && !AdvisorHub.CanReask(AdvisorHub.ReaskMinMs-1,false) && !AdvisorHub.CanReask(AdvisorHub.TimeoutMs,true),"Re-ask limits");
        int cancelledAttempts=0;var context=new InlineContext();
        using(var hub=new AdvisorHub(context,()=>(sys,p,t)=>{
                Interlocked.Increment(ref cancelledAttempts);
                SpinWait.SpinUntil(()=>LlmCall.Cancelled,5000);
                throw refusal("STOPPED-C。");
            },()=>"R-QC")){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("q2"));
            Expect(hub.Ask(session,"QUESTION-QC") && SpinWait.SpinUntil(()=>Volatile.Read(ref cancelledAttempts)==1,5000),"Re-ask fixture question");
            int before=context.Posted;
            Expect(hub.Cancel(session) && SpinWait.SpinUntil(()=>context.Posted>before,5000) && Volatile.Read(ref cancelledAttempts)==1 &&
                   session.Record.Count==1 && session.Record[0].Error==LlmCall.CancelledText,"A cancelled question was asked again after its refusal");
        }
        Console.WriteLine("LLM re-ask checks passed");
    }
    static void CheckLlm(string dir){
        // Settings: the key round-trips through DPAPI and never reaches the file in clear text.
        string profile=Path.Combine(dir,"llm-profile"), file=Path.Combine(profile,"llm.json");
        const string secret="sk-fixture-0123456789abcdef";
        var settings=new LlmSettings(profile){Route="anthropic",Transcripts=Path.Combine(dir,"llm-transcripts")};
        settings.SetModel("anthropic","claude-haiku-5-5");settings.SetKey("anthropic",secret);settings.Save();
        Expect(!File.ReadAllText(file).Contains(secret) && !File.ReadAllText(file).Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret))),"API key stored in clear text");
        var loaded=LlmSettings.Load(profile);
        Expect(loaded.Route=="anthropic" && loaded.Model("anthropic")=="claude-haiku-5-5" && loaded.Key("anthropic")==secret &&
               loaded.Model("openai")=="gpt-6.2-astra" && !loaded.HasKey("openai") && loaded.Transcripts==Path.Combine(dir,"llm-transcripts"),"LLM settings round trip");
        Expect(LlmRoutes.Label(loaded)=="Claude API · claude-haiku-5-5 · 思考程度medium" && LlmRoutes.Label(new LlmSettings(Path.Combine(dir,"llm-none")))=="","LLM route label");
        // Deleting a saved key takes it out of the file; when the file cannot be written (llm.json is a folder here), the
        // key stays in memory too.
        var forget=new LlmSettings(Path.Combine(dir,"llm-forget"));forget.SetKey("anthropic",secret);forget.Save();forget.RemoveKey("anthropic");
        var stuck=new LlmSettings(Path.Combine(dir,"llm-stuck"));stuck.SetKey("anthropic",secret);
        Directory.CreateDirectory(Path.Combine(dir,"llm-stuck","llm.json"));
        bool refused=false;try{stuck.RemoveKey("anthropic");}catch(IOException){refused=true;}catch(UnauthorizedAccessException){refused=true;}
        Expect(!forget.HasKey("anthropic") && !LlmSettings.Load(Path.Combine(dir,"llm-forget")).HasKey("anthropic") && refused && stuck.Key("anthropic")==secret,
               "Saved key not deleted, or deleted in memory though the file was not written");
        // A change is saved as one step: when the file cannot be written, memory stays as it was, a newly typed key included.
        bool changeRefused=false;
        try{stuck.Change(cfg=>{cfg.Route="openai";cfg.Transcripts="T";cfg.SetModel("openai","gpt-x");cfg.SetEffort("claude-code","high");cfg.SetKey("openai",secret);});}
        catch(IOException){changeRefused=true;}catch(UnauthorizedAccessException){changeRefused=true;}
        var savedChange=new LlmSettings(Path.Combine(dir,"llm-change"));savedChange.Change(cfg=>cfg.Route="gemini");
        Expect(changeRefused && stuck.Route=="" && stuck.Transcripts=="" && stuck.Model("openai")=="gpt-6.2-astra" && stuck.Effort("claude-code")=="medium" &&
               !stuck.HasKey("openai") && stuck.Key("anthropic")==secret && LlmSettings.Load(Path.Combine(dir,"llm-change")).Route=="gemini",
               "Settings changed in memory though the file was not written, or a change not saved");
        // Thinking level: only where the route offers a choice; medium unless the player saved another offered level.
        string levelProfile=Path.Combine(dir,"llm-levels");
        var levels=new LlmSettings(levelProfile){Route="claude-code"};
        Expect(levels.Effort("claude-code")=="medium" && levels.Effort("no-such-route")=="" &&
               LlmRoutes.Label(levels)=="Claude訂閱 · claude-opus-5-5 · 思考程度medium","Default thinking level");
        levels.SetEffort("claude-code","low");Expect(levels.Effort("claude-code")=="medium","Thinking level low accepted");
        levels.SetEffort("claude-code","high");levels.Save();levels.Save();
        Expect(LlmSettings.Load(levelProfile).Effort("claude-code")=="high" && Directory.GetFiles(levelProfile,"*.tmp").Length==0,"Thinking level not saved or a temporary file left");
        loaded.SetKey("anthropic",null);loaded.Save();Expect(!LlmSettings.Load(profile).HasKey("anthropic"),"API key not removed");
        File.WriteAllText(file,"{broken");Expect(LlmSettings.Load(profile).Route=="","Corrupt LLM settings not ignored");
        // Setup problems are fatal: the advice window reports them as something to fix in the settings.
        Expect(Throws(()=>LlmProviders.For(new LlmSettings(Path.Combine(dir,"llm-none"))),true,"尚未設定"),"Unconfigured route accepted");
        Expect(Throws(()=>LlmProviders.For("anthropic","claude-opus-5-5",null),true,"API key"),"Missing key accepted");
        Expect(Throws(()=>LlmProviders.For("openai","gpt 6; rm",secret),true,"模型"),"Bad model name accepted");
        // Claude request: cached system block, the default thinking level, no sampling knobs; fallback only where the API offers it.
        var claude=LlmJson.Parse(LlmProviders.AnthropicBody("claude-opus-5-5","RULES","SITUATION"));
        var block=((object[])claude["system"])[0] as Dictionary<string,object>;
        Expect(Equals(claude["max_tokens"],LlmProviders.MaxOutputTokens) && Equals(LlmJson.Obj(block,"cache_control")["type"],"ephemeral") && Equals(block["text"],"RULES") &&
               Equals(LlmJson.Obj(claude,"output_config")["effort"],"medium") && Equals(claude["fallbacks"],"default") &&
               new[]{"temperature","top_p","top_k","thinking"}.All(k=>!claude.ContainsKey(k)),"Claude request shape");
        Expect(!LlmJson.Parse(LlmProviders.AnthropicBody("claude-haiku-5-5","R","S")).ContainsKey("fallbacks") &&
               !LlmProviders.AnthropicHeaders(secret,"claude-haiku-5-5").ContainsKey("anthropic-beta") &&
               LlmProviders.AnthropicHeaders(secret,"claude-opus-5-5")["anthropic-beta"]==LlmProviders.AnthropicFallbackBeta,"Claude fallback scope");
        Func<int,string,LlmProviders.HttpReply> reply=(status,body)=>new LlmProviders.HttpReply{Status=status,Body=body};
        Expect(LlmProviders.AnthropicReply(reply(200,"{\"content\":[{\"type\":\"thinking\",\"thinking\":\"x\"},{\"type\":\"text\",\"text\":\"{\\\"choice\\\": 1}\"}],\"stop_reason\":\"end_turn\"}"))=="{\"choice\": 1}","Claude reply text");
        Expect(Throws(()=>LlmProviders.AnthropicReply(reply(200,"{\"content\":[],\"stop_reason\":\"refusal\"}")),false,"安全機制中止"),"Claude refusal");
        // The sseAnswer reply: text blocks only, usage from both ends of the stream, the text so far reported while it
        // is read, and what a first model wrote dropped at a fallback block.
        Func<string,string> sseRead=events=>LlmProviders.ReadAnthropic(new StringReader(events));
        string sseHello="event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"content\":[],\"usage\":{\"input_tokens\":25,\"cache_read_input_tokens\":9000,\"cache_creation_input_tokens\":0,\"output_tokens\":1}}}\n\n"+
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n"+
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"SECRET\"}}\n\n"+
            "event: ping\ndata: {\"type\":\"ping\"}\n\n"+
            "event: content_block_delta\r\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hello\"}}\r\n\r\n"+
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"!\"}}\n\n"+
            "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null},\"usage\":{\"output_tokens\":15}}\n\n"+
            "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\nevent: later\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"AFTER\"}}\n\n";
        var sseSeen=new List<string>();LlmUsage sseCounted=null;
        string sseAnswer=LlmCall.Watch(sseSeen.Add,u=>sseCounted=u,()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello))));
        Expect(sseAnswer=="Hello!" && sseSeen.Count>0 && sseSeen[0]=="Hello" && !sseSeen.Any(x=>x.Contains("SECRET")) &&
               sseCounted!=null && sseCounted.Input==9025 && sseCounted.CacheRead==9000 && sseCounted.Output==15,"Claude sseAnswer reply: "+sseAnswer+" "+sseSeen.Count);
        Expect(LlmJson.Parse(LlmProviders.AnthropicBody("claude-opus-5-5","R","S"))["stream"].Equals(true),"Claude request not sseAnswer");
        string sseMoved=sseHello.Replace("event: ping\ndata: {\"type\":\"ping\"}\n\n","").Replace("event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"!\"}}\n\n",
            "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"fallback\"}}\n\n"+
            "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":3,\"delta\":{\"type\":\"text_delta\",\"text\":\"Second\"}}\n\n");
        sseSeen.Clear();
        Expect(LlmCall.Watch(sseSeen.Add,u=>{},()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseMoved))))=="HelloSecond" && !sseSeen.Contains(""),"Claude fallback lost the text before it");
        // A text block that opens with text keeps it; a text piece that is not text ends the answer.
        Expect(LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Replace("\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}","\"content_block\":{\"type\":\"text\",\"text\":\"Oh. \"}"))))=="Oh. Hello!" &&
               Throws(()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Replace("\"text\":\"!\"","\"text\":null")))),false,"中斷"),"Claude text block start or a text piece that is not text");
        // An error event inside the stream, a stream that ends early, a refusal at the end, and an HTTP error's plain body.
        Expect(Throws(()=>LlmProviders.AnthropicReply(reply(200,sseRead("event: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n"))),false,"529") &&
               Throws(()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Substring(0,sseHello.IndexOf("event: message_delta",StringComparison.Ordinal))))),false,"中斷"),"Claude stream error or cut accepted");
        var sseStopped=Thrown(()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Replace("\"stop_reason\":\"end_turn\"","\"stop_reason\":\"refusal\",\"stop_details\":{\"type\":\"refusal\",\"category\":\"cyber\"}")))));
        Expect(sseStopped!=null && sseStopped.Refused,"Claude refusal at the end of a stream");
        Expect(Throws(()=>LlmProviders.AnthropicReply(reply(401,sseRead("{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}"))),true,"invalid x-api-key") &&
               Throws(()=>LlmProviders.AnthropicReply(reply(401,sseRead("{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}\n"))),true,"401"),"Claude bad key through the stream reader");
        // A stream that opens with other fields is still a stream; an event that cannot be read ends the answer (it
        // is not skipped), a cut or broken stream is no HTTP status, and one event's data lines are bounded together.
        Expect(LlmProviders.AnthropicReply(reply(200,sseRead("retry: 3000\nid: 1\n\n"+sseHello)))=="Hello!","Claude stream that opens with id or retry");
        var sseBroken=Thrown(()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Replace("\"text\":\"!\"}}","\"text\":\"!\"")))));
        var sseCut=Thrown(()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Substring(0,sseHello.IndexOf("event: message_delta",StringComparison.Ordinal))))));
        Expect(sseBroken!=null && sseBroken.Message.Contains("中斷") && sseCut!=null && !sseCut.Message.Contains("HTTP") && !sseBroken.Message.Contains("HTTP"),"Claude broken event accepted or shown as an HTTP status");
        // An end without a stop reason, and a piece without a type, end the answer as unreadable too.
        Expect(Throws(()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Replace("\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null}","\"delta\":{}")))),false,"中斷") &&
               Throws(()=>LlmProviders.AnthropicReply(reply(200,sseRead(sseHello.Replace("{\"type\":\"text_delta\",\"text\":\"!\"}","{\"text\":\"!\"}")))),false,"中斷"),"Claude stream without a stop reason or with an untyped piece accepted");
        var sseFlood=new StringBuilder("event: content_block_delta\n");
        string sseDataLine="data: "+new string('x',1<<20)+"\n";
        for(int i=0;i<6;i++)sseFlood.Append(sseDataLine);
        Expect(Throws(()=>sseRead(sseFlood.ToString()),false,"大小上限"),"Claude event without an end kept growing");
        Expect(AdvisorPrompt.Showable("<thinking_mode>notes")=="" && AdvisorPrompt.Showable(" <")=="" && AdvisorPrompt.Showable("1000 LP即可")=="1000 LP即可" && AdvisorPrompt.Showable(null)=="","Advice preview of a reply that opens with a tag");
        // Over a real connection the text is reported while the stream is still being sent: a local server writes four
        // text events 400 ms apart, and the first report must come well before the last event is written.
        var sseServer=new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0);sseServer.Start();
        try{
            int ssePort=((System.Net.IPEndPoint)sseServer.LocalEndpoint).Port;
            var sseClock=System.Diagnostics.Stopwatch.StartNew();long sseLastSent=0;bool sseCompressionAsked=false;
            var sseServing=System.Threading.Tasks.Task.Run(()=>{
                using(var c=sseServer.AcceptTcpClient())using(var net=c.GetStream()){
                    var head=new StringBuilder();int b,ends=0;
                    while(ends<4 && (b=net.ReadByte())>=0){head.Append((char)b);ends=(b=='\r' || b=='\n')?ends+1:0;}
                    int length=int.Parse(System.Text.RegularExpressions.Regex.Match(head.ToString(),@"(?i)content-length:\s*(\d+)").Groups[1].Value);
                    sseCompressionAsked=!System.Text.RegularExpressions.Regex.IsMatch(head.ToString(),@"(?im)^accept-encoding:\s*identity\s*$");
                    for(int got=0;got<length;){int n=net.Read(new byte[4096],0,Math.Min(4096,length-got));if(n<=0)break;got+=n;}
                    Action<string> write=s=>{var bytes=Encoding.UTF8.GetBytes(s);net.Write(bytes,0,bytes.Length);net.Flush();};
                    write("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
                    for(int i=1;i<=4;i++){
                        write("event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"P"+i+" \"}}\n\n");
                        sseLastSent=sseClock.ElapsedMilliseconds;
                        if(i<4)Thread.Sleep(400);
                    }
                    write("event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":4}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                }
            });
            var sseTimes=new List<long>();
            string sseLive=LlmCall.Watch(s=>sseTimes.Add(sseClock.ElapsedMilliseconds),u=>{},()=>LlmProviders.AnthropicReply(
                LlmProviders.Send("POST","http://127.0.0.1:"+ssePort+"/",null,"application/json","text/event-stream","{}",10000,LlmProviders.ReadAnthropic,true)));
            sseServing.Wait(5000);
            Expect(sseLive=="P1 P2 P3 P4 " && sseTimes.Count>=2 && sseTimes[0]+600<sseLastSent && !sseCompressionAsked,
                "Claude stream not shown while it is written: "+sseLive+" updates "+sseTimes.Count+" first "+(sseTimes.Count>0?sseTimes[0]:-1)+" last sent "+sseLastSent);
        }finally{sseServer.Stop();}
        Expect(AdvisorHub.Stats(121.6,null)=="（耗時122秒）" && AdvisorHub.Stats(7,new LlmUsage{Input=9025,CacheRead=9000,Output=12345})=="（耗時7秒；輸入9,025 tokens，其中9,000由快取讀取；輸出12,345 tokens，含思考）","Advice stats line: "+AdvisorHub.Stats(7,new LlmUsage{Input=9025,CacheRead=9000,Output=12345}));
        Expect(Throws(()=>LlmProviders.AnthropicReply(reply(401,"{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}")),true,"401"),"Claude bad key not fatal");
        Expect(Throws(()=>LlmProviders.AnthropicReply(reply(529,"{}")),false,"529"),"Claude overload treated as fatal");
        string echoed=null;
        try{LlmProviders.Scrubbed(secret,(s,p,t)=>{throw new LlmException("Incorrect API key provided: sk-fix***cdef; "+secret,true);})("S","P",1000);}
        catch(LlmException e){echoed=e.Message;}
        Expect(echoed!=null && !echoed.Contains(secret) && !echoed.Contains("sk-") && echoed.Contains("[API key]"),"API key echoed in an error message");
        // A key without a known prefix, echoed where the provider's detail is cut short: it is masked before the cut, so
        // no piece of it stays in the message.
        const string plainKey="fixture0123456789ABCDEFGHIJKLMNOP";
        string cutShort=null;
        try{LlmProviders.Scrubbed(plainKey,(s,p,t)=>LlmProviders.AnthropicReply(reply(401,"{\"error\":{\"message\":\""+new string('x',150)+plainKey+" is not valid\"}}"),plainKey))("S","P",1000);}
        catch(LlmException e){cutShort=e.Message;}
        Expect(cutShort!=null && cutShort.Contains("401") && cutShort.Contains("[API key]") && !cutShort.Contains(plainKey.Substring(0,6)),
               "Part of an API key left where an error detail was cut short");
        // OpenAI and Gemini: request shape and reply text extraction.
        var openai=LlmJson.Parse(LlmProviders.OpenAIBody("gpt-6.2-astra","RULES","SITUATION"));
        var first=((object[])openai["input"])[0] as Dictionary<string,object>;
        Expect(Equals(first["role"],"developer") && Equals(LlmJson.Obj(openai,"reasoning")["effort"],"medium") && Equals(openai["store"],false) &&
               !openai.ContainsKey("max_output_tokens"),"OpenAI request shape");
        Expect(LlmProviders.OpenAIReply(reply(200,"{\"status\":\"completed\",\"output\":[{\"type\":\"reasoning\"},{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"choice\\\": 0}\"}]}]}"))=="{\"choice\": 0}","OpenAI reply text");
        Expect(Throws(()=>LlmProviders.OpenAIReply(reply(200,"{\"status\":\"incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"output\":[]}")),false,"max_output_tokens"),"OpenAI incomplete");
        Expect(Throws(()=>LlmProviders.OpenAIReply(reply(429,"{\"error\":{\"message\":\"quota\",\"type\":\"insufficient_quota\",\"code\":\"insufficient_quota\"}}")),true,"429"),"OpenAI quota not fatal");
        var gemini=LlmJson.Parse(LlmProviders.GeminiBody("gemini-4-hydrogen","RULES","SITUATION"));
        Expect(Equals(gemini["system_instruction"],"RULES") && Equals(LlmJson.Obj(gemini,"generation_config")["thinking_level"],"medium") && Equals(gemini["store"],false) &&
               !LlmJson.Obj(gemini,"generation_config").ContainsKey("max_output_tokens"),"Gemini request shape");
        Expect(LlmProviders.GeminiReply(reply(200,"{\"status\":\"completed\",\"steps\":[{\"type\":\"thought\"},{\"type\":\"model_output\",\"content\":[{\"type\":\"text\",\"text\":\"{\\\"choice\\\": 2}\"}]}]}"))=="{\"choice\": 2}","Gemini reply text");
        // Claude Code: a run whose init record lists any tool or MCP server is refused; only a one-turn answer passes, or
        // Claude Code's own single retry after a safety stop.
        const string init="{\"type\":\"system\",\"subtype\":\"init\",\"tools\":[],\"mcp_servers\":[]}\n";
        Expect(LlmClaudeCode.Reply(init+"{\"type\":\"result\",\"is_error\":false,\"num_turns\":1,\"result\":\"{\\\"choice\\\": 3}\"}\n","")=="{\"choice\": 3}","Claude Code reply");
        Expect(Throws(()=>LlmClaudeCode.Reply("{\"type\":\"system\",\"subtype\":\"init\",\"tools\":[\"Bash\"],\"mcp_servers\":[]}\n{\"type\":\"result\",\"is_error\":false,\"num_turns\":1,\"result\":\"x\"}\n",""),true,"工具"),"Claude Code with tools accepted");
        Expect(Throws(()=>LlmClaudeCode.Reply("{\"type\":\"system\",\"subtype\":\"init\",\"mcp_servers\":[]}\n",""),true,"工具"),"Claude Code without a tools list accepted");
        Expect(Throws(()=>LlmClaudeCode.Reply("","error: unknown option '--safe-mode'"),true,"unknown option"),"Old Claude Code accepted");
        Expect(Throws(()=>LlmClaudeCode.Reply(init+"{\"type\":\"result\",\"is_error\":false,\"num_turns\":2,\"result\":\"x\"}\n",""),false,null),"Multi-turn Claude Code answer accepted");
        // The retry's shape as in replay run 09 (2026-12-09): one safety stop, one synthetic retry message and no other user
        // message, no tool use. A second stop, a second retry, a plain user message or a tool call is still refused.
        const string retry="{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"stopped\"}]},\"isSynthetic\":true,\"refusal_retry\":true}\n";
        const string said="{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"a\"}]}}\n";
        Func<string,string,string> twoTurns=(between,stops)=>init+said+between+said+"{\"type\":\"result\",\"is_error\":false,\"num_turns\":2,"+stops+"\"result\":\"retried\"}\n";
        Expect(LlmClaudeCode.Reply(twoTurns(retry,"\"safety_stops\":1,"),"")=="retried","Claude Code safety retry refused");
        foreach(var bad in new[]{twoTurns(retry,""),twoTurns(retry,"\"safety_stops\":2,"),twoTurns(retry+retry,"\"safety_stops\":1,"),
                twoTurns(retry.Replace("\"isSynthetic\":true,",""),"\"safety_stops\":1,"),
                twoTurns(retry+said.Replace("\"text\",\"text\":\"a\"","\"tool_use\",\"name\":\"Bash\""),"\"safety_stops\":1,")})
            Expect(Throws(()=>LlmClaudeCode.Reply(bad,""),false,null),"Claude Code second turn accepted: "+bad);
        Expect(Throws(()=>LlmClaudeCode.Reply(init+"{\"type\":\"result\",\"is_error\":true,\"num_turns\":1,\"result\":\"Not logged in · Please run /login\"}\n",""),true,null),"Logged-out Claude Code not fatal");
        // A subscription session that ran out, in the CLI's words of 2026-12-10, is a login problem too: fatal, with the hint.
        Expect(Throws(()=>LlmClaudeCode.Reply(init+"{\"type\":\"result\",\"is_error\":true,\"num_turns\":1,\"result\":\"Failed to authenticate: OAuth session expired and could not be refreshed\"}\n",""),true,"請在命令列執行claude登入"),
            "Expired Claude Code login not fatal or without its hint");
        // A refusal names its kind after its first sentences; the error keeps that part.
        Expect(Throws(()=>LlmClaudeCode.Reply(init+"{\"type\":\"result\",\"is_error\":true,\"num_turns\":1,\"result\":\"API Error: Opus 5.5's safeguards flagged this message (https://www.anthropic.com/legal/aup). This sometimes happens with safe, normal conversations. Claude Code can't respond to this message with Opus 5.5.\\n\\nDetails: `[reasoning_extraction]`\"}\n",""),false,"[reasoning_extraction]"),
            "Claude Code refusal cut before its details");
        Expect(LlmClaudeCode.Quote("")=="\"\"" && LlmClaudeCode.Quote("a b")=="\"a b\"" && LlmClaudeCode.Quote("a\"b")=="\"a\\\"b\"" &&
               LlmClaudeCode.Quote(@"C:\x y\")=="\"C:\\x y\\\\\"" && LlmClaudeCode.Arguments("claude-haiku-5-5",@"C:\t\s.txt").Contains(" --tools \"\" "),"Claude Code argument quoting");
        // Exactly one --effort, the chosen level when offered (also through StartInfo), else medium: low, and ultracode,
        // which Claude Code also takes for --effort and which would turn on its own agents.
        Func<string,string> ccLevel=level=>{
            var found=System.Text.RegularExpressions.Regex.Matches(LlmClaudeCode.StartInfo(@"C:\t\claude.exe","claude-haiku-5-5",@"C:\t\s.txt",@"C:\t",level).Arguments,"--effort (\\S+)");
            return found.Count==1?found[0].Groups[1].Value:"count "+found.Count;
        };
        Expect(LlmClaudeCode.Efforts.All(l=>ccLevel(l)==l) && ccLevel("low")=="medium" && ccLevel("ultracode")=="medium" &&
               LlmClaudeCode.Arguments("claude-haiku-5-5",@"C:\t\s.txt").Contains(" --effort medium "),"Claude Code thinking level");
        // The question wait is whole minutes: the settings dialog shows it in minutes.
        Expect(AdvisorHub.TimeoutMs%60000==0,"Advice wait not in whole minutes");
        // With -p Claude Code always uses an ANTHROPIC_API_KEY it inherits, so the subscription route must not pass one on;
        // nor CLAUDE_CODE_EFFORT_LEVEL, which Claude Code ranks above --effort.
        // Nor a variable that sends the requests to another address or adds headers; a proxy setting stays, and fast
        // mode is switched off whatever the player's environment says.
        string[] dropped={"ANTHROPIC_API_KEY","ANTHROPIC_FEDERATION_RULE_ID","ANTHROPIC_ORGANIZATION_ID","ANTHROPIC_BASE_URL","ANTHROPIC_CUSTOM_HEADERS",
            "CLAUDE_CODE_USE_BEDROCK","CLAUDE_CODE_USE_ANTHROPIC_AWS","CLAUDE_CODE_EFFORT_LEVEL"},kept={"CLAUDE_CODE_OAUTH_TOKEN","HTTPS_PROXY"};
        var saved=dropped.Concat(kept).ToDictionary(n=>n,n=>Environment.GetEnvironmentVariable(n));
        try{
            foreach(var n in saved.Keys)Environment.SetEnvironmentVariable(n,"checks-placeholder");
            var child=LlmClaudeCode.StartInfo(@"C:\t\claude.exe","claude-haiku-5-5",@"C:\t\s.txt",@"C:\t").EnvironmentVariables;
            Expect(dropped.All(n=>!child.ContainsKey(n)) && kept.All(n=>child[n]=="checks-placeholder") && child.ContainsKey("PATH"),
                "Claude Code child keeps other credentials, a routing variable or the effort variable, or loses its environment");
            string fastWas=Environment.GetEnvironmentVariable("CLAUDE_CODE_DISABLE_FAST_MODE");
            Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_FAST_MODE","0");
            try{
                Expect(LlmClaudeCode.StartInfo(@"C:\t\claude.exe","claude-haiku-5-5",@"C:\t\s.txt",@"C:\t").EnvironmentVariables["CLAUDE_CODE_DISABLE_FAST_MODE"]=="1",
                    "Claude Code child can run in fast mode");
            }finally{Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_FAST_MODE",fastWas);}
        }finally{foreach(var e in saved)Environment.SetEnvironmentVariable(e.Key,e.Value);}
        // Antigravity: hooks fail open, so a reply passes only with this agent in strict mode, text steps only and a hook
        // record of exactly one model call and no tool call.
        const string agyInit="{\"event\":\"init\",\"conversation_id\":\"0f8fad5b-d9cb-469f-a165-70867728950e\",\"init\":{\"agent\":\"ygo-lan-duel\",\"permission_mode\":\"strict\"}}\n";
        const string agyText="{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"user_input\",\"state\":\"DONE\"}}\n"+
            "{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"system_message\",\"state\":\"DONE\"}}\n"+
            "{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"agent_response\",\"state\":\"DONE\",\"text_delta\":\"x\"}}\n";
        const string agyDone="{\"event\":\"result\",\"result\":{\"status\":\"SUCCESS\",\"response\":\"{\\\"choice\\\": 2}\",\"num_turns\":3}}\n";
        // The other routes show their answer while it is written too, and report what it took, where they say.
        var lvSeen=new List<string>();LlmUsage lvUsed=null;
        Func<Func<string>,string> lvWatch=work=>{lvSeen.Clear();lvUsed=null;return LlmCall.Watch(lvSeen.Add,u=>lvUsed=u,work);};
        // OpenAI Responses API, and the ChatGPT plan route that reads the same events.
        string lvOpenAI="event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"status\":\"in_progress\"}}\n\n"+
            "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"He\"}\n\n"+
            "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"llo\"}\n\n";
        string lvOpenAIDone="event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"reasoning\"},{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Hello\"}]}],"+
            "\"usage\":{\"input_tokens\":100,\"input_tokens_details\":{\"cached_tokens\":80},\"output_tokens\":20}}}\n\n";
        string lvAnswer=lvWatch(()=>LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI+lvOpenAIDone)))));
        Expect(lvAnswer=="Hello" && lvSeen.Count>0 && lvSeen[0]=="He" && lvUsed!=null && lvUsed.Input==100 && lvUsed.CacheRead==80 && lvUsed.Output==20 &&
               LlmJson.Parse(LlmProviders.OpenAIBody("gpt-x","R","S"))["stream"].Equals(true),"OpenAI streamed reply: "+lvAnswer+" "+lvSeen.Count);
        Expect(Throws(()=>LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI)))),false,"中斷") &&
               Throws(()=>LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI+"event: response.failed\ndata: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"server_error\",\"message\":\"boom\"}}}\n\n")))),false,"boom") &&
               Throws(()=>LlmProviders.OpenAIStreamReply(reply(401,LlmChatGpt.ReadEvents(new StringReader("{\"error\":{\"message\":\"bad key\",\"code\":\"invalid_api_key\"}}")))),true,"401"),"OpenAI stream cut, failed or refused at the door");
        lvAnswer=lvWatch(()=>LlmChatGpt.Reply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI+lvOpenAIDone)))));
        Expect(lvAnswer=="Hello" && lvSeen.Count>0 && lvUsed!=null && lvUsed.Output==20,"ChatGPT streamed reply shown and counted: "+lvAnswer);
        // Gemini Interactions API: only the model_output step is the answer; thoughts are not.
        string lvGemini="event: interaction.created\ndata: {\"interaction\":{\"id\":\"v1_x\",\"status\":\"in_progress\"},\"event_type\":\"interaction.created\"}\n\n"+
            "event: step.start\ndata: {\"index\":0,\"step\":{\"type\":\"thought\"},\"event_type\":\"step.start\"}\n\n"+
            "event: step.delta\ndata: {\"index\":0,\"delta\":{\"type\":\"thought_summary\",\"content\":{\"type\":\"text\",\"text\":\"NOTES\"}},\"event_type\":\"step.delta\"}\n\n"+
            "event: step.stop\ndata: {\"index\":0,\"event_type\":\"step.stop\"}\n\n"+
            "event: step.start\ndata: {\"index\":1,\"step\":{\"type\":\"model_output\"},\"event_type\":\"step.start\"}\n\n"+
            "event: step.delta\ndata: {\"index\":1,\"delta\":{\"text\":\"1, 2, \",\"type\":\"text\"},\"event_type\":\"step.delta\"}\n\n"+
            "event: step.delta\ndata: {\"index\":1,\"delta\":{\"text\":\"3\",\"type\":\"text\"},\"event_type\":\"step.delta\"}\n\n";
        string lvGeminiDone="event: interaction.completed\ndata: {\"interaction\":{\"status\":\"completed\",\"usage\":{\"total_input_tokens\":50,\"total_cached_tokens\":10,\"total_output_tokens\":7,\"total_thought_tokens\":3}},\"event_type\":\"interaction.completed\"}\n\n";
        lvAnswer=lvWatch(()=>LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini+lvGeminiDone)))));
        Expect(lvAnswer=="1, 2, 3" && lvSeen.Count>0 && lvSeen[0]=="1, 2, " && !lvSeen.Any(x=>x.Contains("NOTES")) && lvUsed!=null && lvUsed.Input==50 && lvUsed.CacheRead==10 && lvUsed.Output==10 &&
               LlmJson.Parse(LlmProviders.GeminiBody("gemini-x","R","S"))["stream"].Equals(true),"Gemini streamed reply: "+lvAnswer+" "+lvSeen.Count);
        var lvCut=Thrown(()=>LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini)))));
        Expect(lvCut!=null && lvCut.Message.Contains("中斷") && !lvCut.Message.Contains("HTTP") &&
               Throws(()=>LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini+"event: error\ndata: {\"error\":{\"code\":\"safety\",\"message\":\"blocked\"},\"event_type\":\"error\"}\n\n")))),false,"安全") &&
               Throws(()=>LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini.Replace("\"text\":\"3\"","\"text\":3")+lvGeminiDone)))),false,"中斷") &&
               Throws(()=>LlmProviders.GeminiReply(reply(400,LlmProviders.ReadGemini(new StringReader("{\"error\":{\"code\":\"invalid_request\",\"message\":\"bad\"}}")))),true,"400"),"Gemini stream cut, blocked, broken or refused at the door");
        // Claude Code: the partial lines are shown, a new message starts the text over, and the result's usage is reported.
        Func<string[],string> lvPartial=lines=>{lvWatch(()=>{var shown=new LlmClaudeCode.PartialText();foreach(var one in lines)LlmClaudeCode.Partial(one,shown);return "";});return string.Join("|",lvSeen.ToArray());};
        Func<string,string> lvDelta=piece=>"{\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\""+piece+"\"}}}";
        string lvInit=init.Trim(),lvStart="{\"type\":\"stream_event\",\"event\":{\"type\":\"message_start\"}}";
        Expect(lvPartial(new[]{lvDelta("EARLY"),lvInit,lvDelta("OLD"),lvStart,
                   "{\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_delta\",\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"NOTES\"}}}",lvDelta("NEW")})=="OLD||NEW","Claude Code partial text: "+string.Join("|",lvSeen.ToArray()));
        // Nothing is shown of a run that offers tools, and nothing more once a tool use or a turn of the player's appears.
        Expect(lvPartial(new[]{lvInit.Replace("\"tools\":[]","\"tools\":[\"Bash\"]"),lvDelta("X")})=="" &&
               lvPartial(new[]{lvInit,lvDelta("A"),"{\"type\":\"stream_event\",\"event\":{\"type\":\"content_block_start\",\"content_block\":{\"type\":\"tool_use\"}}}",lvDelta("B")})=="A|" &&
               lvPartial(new[]{lvInit,lvDelta("A"),"{\"type\":\"user\",\"message\":{}}",lvDelta("B")})=="A|" &&
               lvPartial(new[]{lvInit,"{\"type\":\"user\",\"isSynthetic\":true,\"refusal_retry\":true}",lvDelta("R")})=="R" &&
               lvPartial(new[]{lvInit,"{\"type\":\"user\",\"isSynthetic\":true,\"refusal_retry\":true}",lvDelta("R"),"{\"type\":\"user\",\"isSynthetic\":true,\"refusal_retry\":true}",lvDelta("S")})=="R|","Claude Code partial text shown past its anti-cheat conditions: "+string.Join("|",lvSeen.ToArray()));
        // A long stream of small events stays under the size limit: only its text is kept. And a Gemini text piece of a
        // step that is not the answer now, or of one that never started, is not part of the answer.
        var lvLong=new StringBuilder();
        for(int i=0;i<3000;i++)lvLong.Append("event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\""+new string('i',1500)+"\",\"delta\":\"a\"}\n\n");
        string lvKept=LlmChatGpt.ReadEvents(new StringReader(lvLong+lvOpenAIDone));
        Expect(lvKept.Length<400000 && LlmProviders.OpenAIStreamReply(reply(200,lvKept))=="Hello" && LlmChatGpt.Events(lvKept).Count(e=>LlmJson.Str(e,"type")=="response.output_text.delta")==1 && LlmJson.Str(LlmChatGpt.Events(lvKept).First(),"delta").Length==3000,"OpenAI stream kept the wrapping of every event: "+lvKept.Length);
        // An event that cannot be read between two good pieces ends the answer; it is not skipped. So does a cut stream.
        string lvNoText=lvOpenAIDone.Replace("{\"type\":\"output_text\",\"text\":\"Hello\"}","");
        Expect(LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI+lvNoText))))=="Hello" &&
               Throws(()=>LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI.Replace("\"delta\":\"He\"}","\"delta\":\"He\"")+lvNoText)))),false,"中斷") &&
               Throws(()=>LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI.Replace("\"delta\":\"llo\"","\"delta\":7")+lvNoText)))),false,"中斷") &&
               Throws(()=>LlmChatGpt.Reply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI.Replace("\"delta\":\"llo\"","\"delta\":7")+lvNoText)))),false,"中斷"),"OpenAI or ChatGPT stream with a broken piece answered");
        // A plain JSON body passes the stream reader whole: the quota error keeps its code, and a whole response object
        // is still an answer. An event without a type, and a Gemini step event without an index, end the answer.
        Expect(Throws(()=>LlmProviders.OpenAIStreamReply(reply(429,LlmChatGpt.ReadEvents(new StringReader("{\"error\":{\"message\":\"You exceeded your current quota\",\"code\":\"insufficient_quota\"}}")))),true,"額度") &&
               LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader("{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"Whole\"}]}]}"))))=="Whole" &&
               LlmChatGpt.Error(403,LlmChatGpt.ReadEvents(new StringReader("{\"detail\":\"not allowed here\"}"))).Message.Contains("not allowed here"),"Plain JSON body lost in the stream reader");
        Expect(Throws(()=>LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader(lvOpenAI.Replace("{\"type\":\"response.output_text.delta\",\"delta\":\"llo\"}","{\"delta\":\"llo\"}")+lvNoText)))),false,"中斷") &&
               Throws(()=>LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini.Replace("\"index\":1,","")+lvGeminiDone)))),false,"中斷"),"Event without a type or step without an index answered");
        // The last event without its closing empty line still ends the stream.
        Expect(LlmProviders.OpenAIStreamReply(reply(200,LlmChatGpt.ReadEvents(new StringReader((lvOpenAI+lvOpenAIDone).TrimEnd('\n')))))=="Hello" &&
               LlmChatGpt.Reply(reply(200,LlmChatGpt.ReadEvents(new StringReader((lvOpenAI+lvNoText).TrimEnd('\n')))))=="Hello","Stream whose last event has no closing line");
        // An Antigravity run that is refused at a tool step takes back the text it showed.
        lvWatch(()=>{
            var lvRun=new AgyRun{Markers=()=>"invocation\r\n"};
            lvRun.Feed(agyInit.Trim());lvRun.Feed("{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"agent_response\",\"state\":\"ACTIVE\",\"text_delta\":\"x\"}}");
            lvRun.Feed("{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"agent_response\",\"tool_name\":\"y\"}}");
            return "";
        });
        Expect(string.Join("|",lvSeen.ToArray())=="x|","Antigravity text left after a tool step: "+string.Join("|",lvSeen.ToArray()));
        Expect(LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini+"event: step.delta\ndata: {\"index\":0,\"delta\":{\"text\":\"LATE\",\"type\":\"text\"},\"event_type\":\"step.delta\"}\n\n"+lvGeminiDone))))=="1, 2, 3" &&
               Throws(()=>LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini+"event: step.delta\ndata: {\"index\":9,\"delta\":{\"text\":\"X\",\"type\":\"text\"},\"event_type\":\"step.delta\"}\n\n"+lvGeminiDone)))),false,"中斷"),"Gemini text of another step taken into the answer");
        lvAnswer=lvWatch(()=>LlmClaudeCode.Reply(init+"{\"type\":\"stream_event\",\"event\":{\"type\":\"message_start\"}}\n{\"type\":\"result\",\"is_error\":false,\"num_turns\":1,\"result\":\"DONE\","+
            "\"usage\":{\"input_tokens\":5,\"cache_creation_input_tokens\":10,\"cache_read_input_tokens\":900,\"output_tokens\":44}}\n",""));
        Expect(lvAnswer=="DONE" && lvUsed!=null && lvUsed.Input==915 && lvUsed.CacheRead==900 && lvUsed.Output==44 &&
               LlmClaudeCode.Arguments("m","f").Contains("--include-partial-messages"),"Claude Code usage or partial switch");
        // Antigravity: the text of the agent's response steps.
        lvAnswer=lvWatch(()=>LlmAntigravity.Reply(agyInit+agyText+agyDone,"invocation\r\n",""));
        Expect(lvSeen.Count>0 && lvSeen[0]=="x" && lvUsed==null,"Antigravity partial text: "+lvSeen.Count);
        // Nothing is shown of a run whose hook did not run, ran twice or met a tool.
        Func<string,int> lvAgy=marks=>{lvWatch(()=>{try{LlmAntigravity.Reply(agyInit+agyText+agyDone,marks,"");}catch(LlmException){}return "";});return lvSeen.Count;};
        Expect(lvAgy("")==0 && lvAgy("invocation\r\ninvocation\r\n")==0 && lvAgy("invocation\r\ntool\r\n")==0 && lvAgy("invocation\r\n")>0,"Antigravity partial text shown without its hook check");
        // A marker written after the first piece was shown takes the text back and shows no more.
        lvWatch(()=>{
            string lvMarks="invocation\r\n";var lvRun=new AgyRun{Markers=()=>lvMarks};
            string lvPiece="{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"agent_response\",\"state\":\"ACTIVE\",\"text_delta\":\"x\"}}";
            lvRun.Feed(agyInit.Trim());lvRun.Feed(lvPiece);lvMarks+="tool\r\n";lvRun.Feed(lvPiece);lvMarks="invocation\r\n";lvRun.Feed(lvPiece);
            return "";
        });
        Expect(string.Join("|",lvSeen.ToArray())=="x|","Antigravity partial text went on after a later marker: "+string.Join("|",lvSeen.ToArray()));
        // A Gemini model_output step that opens with text keeps it.
        Expect(lvWatch(()=>LlmProviders.GeminiReply(reply(200,LlmProviders.ReadGemini(new StringReader(lvGemini.Replace("\"step\":{\"type\":\"model_output\"}","\"step\":{\"type\":\"model_output\",\"content\":[{\"type\":\"text\",\"text\":\"0, \"}]}")+lvGeminiDone)))))=="0, 1, 2, 3","Gemini step that opens with text");
        Expect(LlmAntigravity.Reply(agyInit+agyText+agyDone,"invocation\r\n","")=="{\"choice\": 2}","Antigravity reply");
        Expect(Throws(()=>LlmAntigravity.Reply(agyInit+agyText+"{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"tool\",\"state\":\"ERROR\",\"tool_name\":\"search_web\"}}\n"+agyText+agyDone,
               "invocation\r\ntool\r\ninvocation\r\n",""),false,"工具") &&
               Throws(()=>LlmAntigravity.Reply(agyInit+agyText+agyDone,"invocation\r\ntool\r\n",""),false,"工具"),"Antigravity denied tool call accepted");
        Expect(Throws(()=>LlmAntigravity.Reply(agyInit+agyText+"{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"unknown\",\"state\":\"DONE\"}}\n"+agyDone,"invocation\r\n",""),false,"工具") &&
               Throws(()=>LlmAntigravity.Reply(agyInit+agyText+"{\"event\":\"step_update\",\"step_update\":{\"step_type\":\"agent_response\",\"tool_name\":\"x\"}}\n"+agyDone,"invocation\r\n",""),false,"工具"),
               "Antigravity tool step outside the hook accepted");
        Expect(Throws(()=>LlmAntigravity.Reply(agyInit+agyText+agyDone,"",""),true,"hook"),"Antigravity run without its hooks accepted");
        Expect(Throws(()=>LlmAntigravity.Reply(agyInit+agyText+agyDone,"invocation\r\ninvocation\r\n",""),false,null),"Antigravity multi-call answer accepted");
        Expect(Throws(()=>LlmAntigravity.Reply(agyInit.Replace("strict","request-review")+agyText+agyDone,"invocation\r\n",""),true,null),"Antigravity outside strict mode accepted");
        string leaked=null;
        try{LlmAntigravity.Reply("{\"event\":\"result\",\"result\":{\"status\":\"ERROR\",\"error\":\"model x is not recognized (C:/Users/fixture/AppData/x)\"}}\n","","");}
        catch(LlmException e){if(e.Fatal)leaked=e.Message;}
        Expect(leaked!=null && leaked.Contains("模型") && !leaked.Contains("fixture"),"Antigravity model error not fatal or shows a profile path");
        // The path scrub (also used for a transcript's reasons): a profile folder with a space goes whole, a web address
        // stays, and the launcher's wording after a path stays.
        Expect(LlmAntigravity.Scrub(@"open 'C:\Users\John Smith\.claude.json' failed",@"C:\Users\John Smith")=="open '[路徑]' failed" &&
               LlmAntigravity.Scrub(@"EPERM C:/Users/John Smith/AppData/x.txt denied",@"C:\Users\John Smith")=="EPERM [路徑] denied" &&
               LlmAntigravity.Scrub(@"open 'C:\Users\John Smith\My Docs\a.txt' failed",@"C:\Users\John Smith")=="open '[路徑]' failed" &&
               LlmAntigravity.Scrub("找不到 C:\\x\\y。請重試",@"C:\Users\Nobody")=="找不到 [路徑]。請重試" &&
               LlmAntigravity.Scrub(@"read ""D:\My Games\Other User\a b.txt"" failed",@"C:\Users\Nobody")==@"read ""[路徑]"" failed" &&
               LlmAntigravity.Scrub("啟動失敗（EPERM C:\\Users\\x\\y）。請確認",@"C:\Users\Nobody")=="啟動失敗（EPERM [路徑]）。請確認" &&
               LlmAntigravity.Scrub("see https://example.com/a/b now",@"C:\Users\Nobody")=="see https://example.com/a/b now","Path scrub leaves part of a path or cuts other text");
        // The hook script, run the way agy runs it, in a folder with a space and CJK text: deny a tool, pass a model call, record both.
        string agyRoot=Path.Combine(dir,"agy 測試");
        LlmAntigravity.Prepare(agyRoot);
        Func<string,string> hook=evt=>{
            var info=new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"cmd.exe"),"/s /c \"\""+LlmAntigravity.HookPath(agyRoot)+"\" "+evt+"\""){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,WorkingDirectory=agyRoot};
            using(var p=System.Diagnostics.Process.Start(info)){
                // Output and exit share one deadline, so a hook script that hangs fails the check instead of stalling the run.
                var hookOut=p.StandardOutput.ReadToEndAsync();
                p.StandardInput.Write("{\"hookEventName\":\"PreToolUse\",\"lastUserInput\":\"x\"}");p.StandardInput.Close();
                bool hookDone=p.WaitForExit(10000) && hookOut.Wait(5000);
                if(!hookDone)LlmClaudeCode.KillTree(p.Id);
                Expect(hookDone,"Antigravity hook script did not finish");
                return hookOut.Result.Trim();
            }
        };
        Expect(Equals(LlmJson.Parse(hook("tool"))["decision"],"deny") && hook("invocation")=="{}" &&
               File.ReadAllText(LlmAntigravity.MarkerPath(agyRoot))=="tool\r\ninvocation\r\n","Antigravity hook script");
        // The launch line, run by cmd.exe from a folder with a space, "&" and CJK text: the message file reaches the program's
        // stdin as written, with no BOM in front, and a model name that cmd would parse is refused.
        // Every run of the CLI started here has its background updater turned off: that updater opens a console window.
        // The child compares the one variable itself and answers by exit code: no environment text is read or shown.
        // The name is written out here, not taken from the launcher's constant: a misspelt constant must fail.
        using(var p=LlmAntigravity.Start("/d /c if \"%AGY_CLI_DISABLE_AUTO_UPDATE%\"==\"true\" (exit 0) else (exit 3)",dir)){
            bool ended=p.WaitForExit(10000);
            if(!ended)LlmClaudeCode.KillTree(p.Id);
            Expect(ended && p.ExitCode==0,"Antigravity updater not turned off");
        }
        string launchRoot=Path.Combine(dir,"agy & 測試");
        Directory.CreateDirectory(launchRoot);
        string fakeAgy=Path.Combine(launchRoot,"fake agy.cmd");
        File.WriteAllText(fakeAgy,"@echo off\r\nfindstr /r \"^\"\r\n",Encoding.ASCII);
        LlmAntigravity.WriteMessage(launchRoot,"規則\n第二行");
        string sent=LlmAntigravity.Message("規則\n第二行"),received;
        using(var p=LlmAntigravity.Start(LlmAntigravity.CommandLine(fakeAgy,"gemini-4-hydrogen-low",launchRoot),launchRoot)){
            // Raw bytes: the StandardOutput reader would drop a BOM itself. Output and exit share one deadline.
            var bytes=new MemoryStream();var copied=p.StandardOutput.BaseStream.CopyToAsync(bytes);
            bool launchDone=p.WaitForExit(10000) && copied.Wait(5000);
            if(!launchDone)LlmClaudeCode.KillTree(p.Id);
            Expect(launchDone,"Antigravity launch line did not finish");
            received=new UTF8Encoding(false).GetString(bytes.ToArray());
        }
        Expect(received.Replace("\r","").TrimEnd('\n')==sent,"Antigravity stdin from the launch line");
        Expect(Throws(()=>LlmAntigravity.CommandLine(fakeAgy,"x&calc",launchRoot),true,"模型") &&
               Throws(()=>LlmAntigravity.CommandLine(fakeAgy,"gemini-4-hydrogen-low\n",launchRoot),true,"模型"),"Antigravity model name with cmd characters accepted");
        // The injection hook: the latest board goes with every question, after the earlier answers and before the question.
        var snapA=new AdvisorSnapshot{Pid=4242,Seat=0,Turn=3,Phase=2,MyTurn=true,Duel="a1",Deck="DECK-LIST",Situation="BOARD-A",Received=DateTime.Now};
        var snapB=new AdvisorSnapshot{Pid=4242,Seat=0,Turn=4,Phase=3,MyTurn=false,Duel="a1",Deck="DECK-LIST",Situation="BOARD-B",Received=DateTime.Now};
        var history=Enumerable.Range(1,9).Select(i=>new AdvisorExchange{Question="Q"+i,Answer="A"+i}).ToList();
        string system,prompt;
        AdvisorPrompt.Compose(snapB,false,history,"NOW?",out system,out prompt);
        int board=prompt.IndexOf("BOARD-B",StringComparison.Ordinal);
        Expect(system.StartsWith(AdvisorPrompt.Rules,StringComparison.Ordinal) && system.EndsWith("DECK-LIST",StringComparison.Ordinal) &&
               !prompt.Contains("DECK-LIST") && board>prompt.IndexOf("A9",StringComparison.Ordinal) &&
               board==prompt.LastIndexOf("BOARD-B",StringComparison.Ordinal) && prompt.EndsWith("NOW?",StringComparison.Ordinal),"Advice prompt order");
        Expect(!prompt.Contains("Q3") && prompt.Contains("Q4") && prompt.Contains("A9"),"Advice history not trimmed to the newest exchanges");
        AdvisorPrompt.Compose(null,false,null,"Q",out system,out prompt);
        Expect(system==AdvisorPrompt.Rules && prompt.Contains("目前沒有對局資料"),"Advice prompt without a board");
        // The rules ask for a check before answering and for the finished advice alone.
        Expect(AdvisorPrompt.Rules.Contains("送出回答前先自行逐項核對") && AdvisorPrompt.Rules.Contains("核對的過程不要寫進回答") && AdvisorPrompt.Rules.Contains("不要斷言畫面上選擇的先後"),"Advice rules without the check before answering");
        AdvisorPrompt.Compose(snapA,true,null,"Q",out system,out prompt);
        Expect(prompt.Contains("已經結束") && prompt.Contains("BOARD-A"),"Ended duel not marked");
        // The hub: a question uses the game's latest board, one question at a time, on the route fixed when the duel started;
        // a failed question adds nothing to the conversation, a new duel starts a new one, and an ended duel takes no
        // question. The game is this process, so the hub's exit watch stays quiet.
        int gamePid=System.Diagnostics.Process.GetCurrentProcess().Id;
        snapA.Pid=snapB.Pid=gamePid;
        var asked=new List<string>();string fail=null,routeTag="R1";
        var gate=new ManualResetEventSlim(false);
        using(var hub=new AdvisorHub(new InlineContext(),()=>{
                if(fail!=null)throw new LlmException(fail,true);
                string tag=routeTag;
                return (sys,p,t)=>{gate.Wait(5000);lock(asked){asked.Add(p);return tag+":ANSWER"+asked.Count;}};
            },()=>routeTag)){
            hub.Snapshot(snapA);
            var session=hub.Session(gamePid);
            Expect(session.Latest==snapA && session.Duel=="a1" && session.Model=="R1","Hub did not take the snapshot");
            Expect(hub.Ask(session,"first?") && !hub.Ask(session,"again?"),"Hub took a second question while one was pending");
            gate.Set();
            Expect(SpinWait.SpinUntil(()=>!session.Busy,5000),"Hub question did not finish");
            Expect(session.History.Count==1 && session.History[0].Answer=="R1:ANSWER1" && asked[0].Contains("BOARD-A"),"Hub answer not kept");
            routeTag="R2";  // changed during the duel: waits for the next one
            hub.Snapshot(snapB);
            Expect(hub.Ask(session,"second?") && SpinWait.SpinUntil(()=>!session.Busy,5000),"Hub question did not finish");
            Expect(asked.Count==2 && asked[1].Contains("BOARD-B") && !asked[1].Contains("BOARD-A") && asked[1].Contains("R1:ANSWER1") &&
                   session.History.Count==2 && session.History[1].Answer=="R1:ANSWER2" && session.Model=="R1","Hub question without the latest board or on a route changed in the duel");
            // The game sends a line again when the launcher did not take it in time: a second copy of a begin or a
            // board of the duel followed changes nothing.
            hub.Event(gamePid,"a1","begin");hub.Snapshot(snapB);
            Expect(session.Duel=="a1" && session.Latest==snapB && session.History.Count==2 && session.Model=="R1","A repeated begin or board restarted the conversation");
            hub.Event(gamePid,"b2","begin");
            Expect(session.Duel=="b2" && session.Latest==null && session.History.Count==0 && session.Model=="R2","New duel kept the old conversation or route");
            Expect(!AdvisorHub.CanAsk(session) && !hub.Ask(session,"before the board?") && !session.Busy && asked.Count==2,
                   "Question taken before the duel's first board");
            fail="尚未設定LLM建議。";
            hub.Event(gamePid,"c3","begin");
            fail=null;  // fixed during the duel: still waits for the next one
            // A board of the same duel keeps the route fixed at its start.
            hub.Snapshot(new AdvisorSnapshot{Pid=gamePid,Seat=0,Turn=1,Phase=1,MyTurn=true,Duel="c3",Deck="DECK-C",Situation="BOARD-C",Received=DateTime.Now});
            Expect(hub.Ask(session,"third?") && SpinWait.SpinUntil(()=>!session.Busy,5000) && session.History.Count==0 && asked.Count==2,"Failed question kept, or a route fixed in the duel used");
            hub.Event(gamePid,"c3","end");
            hub.Event(gamePid,"c3","end");  // sent again: still the same ended duel
            Expect(session.Ended && session.Closed && session.Duel=="c3" && !hub.Ask(session,"after?"),"Question taken after the duel ended");
        }
        // Each duel's end with a folder set keeps its conversation open for questions about it (marked as ended in the
        // prompt) until the next duel, the game's exit or the launcher's, which writes a new transcript with the
        // questions, answers, deck and last board. Without a folder it is deleted at the end, once a pending answer is
        // back, and takes no further question. Nothing stays in memory once it is closed, and a board sent after the end
        // is not kept.
        string records=Path.Combine(dir,"llm-records"),recordTo=records;
        var hold=new ManualResetEventSlim(true);var recordPrompts=new List<string>();
        Func<string,AdvisorSnapshot> recordBoard=duel=>new AdvisorSnapshot{Pid=gamePid,Seat=0,Turn=7,Phase=2,MyTurn=true,Duel=duel,Deck="DECK-R",Situation="BOARD-"+duel,Received=DateTime.Now};
        Func<string[]> transcripts=()=>Directory.Exists(records)?Directory.GetFiles(records,"YGO-LLM-*.txt"):new string[0];
        Func<string,bool> transcribed=question=>transcripts().Any(f=>File.ReadAllText(f,Encoding.UTF8).Contains(question));
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>{hold.Wait(5000);lock(recordPrompts)recordPrompts.Add(p);return "ANSWER-R";},
                ()=>"Claude API · claude-fixture",()=>recordTo)){
            var session=hub.Session(gamePid);
            hub.Snapshot(recordBoard("d4"));
            Expect(hub.Ask(session,"QUESTION-D") && SpinWait.SpinUntil(()=>!session.Busy,5000) && session.History.Count==1,"Transcript question");
            hub.Event(gamePid,"d4","end");
            var late=recordBoard("d4");late.Situation="BOARD-LATE";
            hub.Snapshot(late);
            Expect(session.Kept && !session.Closed && transcripts().Length==0 && session.Latest!=null && session.Latest.Situation=="BOARD-d4",
                   "Duel with a folder set closed at its end, or a board kept after it");
            Expect(hub.Ask(session,"AFTER-D") && SpinWait.SpinUntil(()=>!session.Busy,5000) && session.History.Count==2 &&
                   recordPrompts.Last().Contains("已經結束"),"Question about an ended duel kept open");
            hub.Snapshot(recordBoard("e5"));
            string text=transcripts().Length==1?File.ReadAllText(transcripts()[0],Encoding.UTF8):"";
            Expect(text.Contains("QUESTION-D") && text.Contains("你（對局結束後）：\r\nAFTER-D") && text.Contains("ANSWER-R") && text.Contains("DECK-R") &&
                   text.Contains("BOARD-d4") && !text.Contains("BOARD-LATE") && text.Contains("Claude API · claude-fixture") &&
                   session.Duel=="e5" && session.History.Count==0,"Duel transcript");
            hold.Reset();
            Expect(hub.Ask(session,"QUESTION-E"),"Transcript question");
            hub.Event(gamePid,"e5","end");
            hold.Set();
            Expect(SpinWait.SpinUntil(()=>!session.Busy,5000) && session.Kept && !session.Closed && session.History.Count==1,"Answer lost at the end of a duel kept open");
            hub.Event(gamePid,"f6","begin");
            Expect(transcripts().Length==2 && transcribed("QUESTION-E"),"Answer pending at the end not in the transcript");
            recordTo="";
            hub.Snapshot(recordBoard("f6"));
            hold.Reset();
            Expect(hub.Ask(session,"QUESTION-F"),"Transcript question");
            hub.Event(gamePid,"f6","end");
            Expect(session.Ended && !session.Kept && !session.Closed && !hub.Ask(session,"late?"),"Duel closed before its pending answer");
            hold.Set();
            Expect(SpinWait.SpinUntil(()=>session.Closed,5000) && session.History.Count==0 && session.Latest==null && transcripts().Length==2 &&
                   !hub.Ask(session,"after?"),"Conversation kept or written without a folder");
            // A duel whose question is still out is closed by the next duel's first board, which ends that call; the next
            // duel then closes at its own end without waiting for the earlier answer.
            hub.Snapshot(recordBoard("g7"));
            hold.Reset();
            Expect(hub.Ask(session,"QUESTION-G"),"Transcript question");
            hub.Event(gamePid,"g7","end");
            hub.Snapshot(recordBoard("h8"));
            hub.Event(gamePid,"h8","end");
            hold.Set();
            Expect(SpinWait.SpinUntil(()=>session.Closed && !session.Busy,5000) && session.Duel=="h8" && session.Latest==null,"A duel stayed open behind an earlier pending answer");
            // The launcher's exit writes a conversation still kept open.
            recordTo=records;
            // A duel kept open without a board (no board came before its end) takes no question and leaves no transcript.
            hub.Event(gamePid,"j0","begin");
            hub.Event(gamePid,"j0","end");
            Expect(session.Kept && session.Latest==null && !AdvisorHub.CanAsk(session) && !hub.Ask(session,"QUESTION-J"),
                   "Question taken in a duel kept open without a board");
            hub.Snapshot(recordBoard("i9"));
            Expect(hub.Ask(session,"QUESTION-I") && SpinWait.SpinUntil(()=>!session.Busy,5000),"Transcript question");
            hub.Event(gamePid,"i9","end");
        }
        Expect(transcripts().Length==3 && transcribed("QUESTION-I"),"Conversation kept open lost at the launcher's exit");
        // A transcript the chosen folder cannot take (a path under a file here) goes to the fallback folder; when the
        // fallback fails too, the conversation is deleted and no error escapes.
        string blocker=Path.Combine(dir,"llm-blocker"),spare=Path.Combine(dir,"llm-spare");File.WriteAllText(blocker,"");
        foreach(string backup in new[]{spare,Path.Combine(blocker,"spare")}){
            AdvisorSession lost;
            using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>"ANSWER-S",()=>"R-S",()=>Path.Combine(blocker,"chosen"),backup)){
                lost=hub.Session(gamePid);
                hub.Snapshot(recordBoard("s1"));
                Expect(hub.Ask(lost,"QUESTION-S") && SpinWait.SpinUntil(()=>!lost.Busy,5000),"Transcript question");
                hub.Event(gamePid,"s1","end");
            }
            Expect(lost.Closed && lost.History.Count==0 && lost.Latest==null,"Conversation kept after a failed save");
        }
        string[] spared=Directory.Exists(spare)?Directory.GetFiles(spare,"YGO-LLM-*.txt"):new string[0];
        Expect(spared.Length==1 && File.ReadAllText(spared[0],Encoding.UTF8).Contains("QUESTION-S") &&
               AdvisorRecord.FallbackFolder(@"C:\p")==@"C:\p\llm-transcripts","Transcript lost when the chosen folder could not be written");
        // A question that gets no answer (a refusal here) goes into the transcript with its reason, in the order asked,
        // and stays out of later questions; a duel with only such a question still leaves a transcript. So does a duel
        // whose only question is still out when the next duel starts: it is recorded as unanswered, and the late answer
        // is not kept. In the reason, a path is cut and a web address stays whole.
        string refusedTo=Path.Combine(dir,"llm-refused");var refusedPrompts=new List<string>();var lateAnswer=new ManualResetEventSlim(false);
        var lateContext=new InlineContext();
        using(var hub=new AdvisorHub(lateContext,()=>(sys,p,t)=>{
                lock(refusedPrompts)refusedPrompts.Add(p);
                if(p.EndsWith("QUESTION-NO"))throw new LlmException(@"REFUSED-X https://example.com/usage C:\Users\Someone\x.txt",false);
                if(p.EndsWith("QUESTION-WAIT")){lateAnswer.Wait(5000);return "ANSWER-LATE";}
                return "ANSWER-T";},()=>"R-T",()=>refusedTo)){
            var session=hub.Session(gamePid);
            hub.Snapshot(recordBoard("t1"));
            Expect(hub.Ask(session,"QUESTION-NO") && SpinWait.SpinUntil(()=>!session.Busy,5000) && session.History.Count==0 && session.Record.Count==1,
                   "Question without an answer not kept for the transcript");
            Expect(hub.Ask(session,"QUESTION-YES") && SpinWait.SpinUntil(()=>!session.Busy,5000) && session.History.Count==1 &&
                   !refusedPrompts.Last().Contains("QUESTION-NO"),"Question without an answer carried into a later question");
            hub.Event(gamePid,"t1","end");
            hub.Snapshot(recordBoard("t2"));
            Expect(hub.Ask(session,"QUESTION-NO") && SpinWait.SpinUntil(()=>!session.Busy,5000),"Transcript question");
            hub.Snapshot(recordBoard("t3"));
            Expect(hub.Ask(session,"QUESTION-WAIT") && session.Asked,"Transcript question");
            hub.Snapshot(recordBoard("t4"));
            // The session is free as soon as its duel closed; the late answer is waited for by the work it posts.
            int lateSeen=lateContext.Posted;
            lateAnswer.Set();
            Expect(SpinWait.SpinUntil(()=>lateContext.Posted>lateSeen,5000) && !session.Busy && session.Duel=="t4" && session.Record.Count==0,"Answer of a closed duel kept in the next one");
        }
        string[] unansweredTexts=Directory.Exists(refusedTo)?Directory.GetFiles(refusedTo,"YGO-LLM-*.txt").Select(f=>File.ReadAllText(f,Encoding.UTF8)).ToArray():new string[0];
        string mixed=unansweredTexts.FirstOrDefault(t=>t.Contains("QUESTION-YES"))??"",waited=unansweredTexts.FirstOrDefault(t=>t.Contains("QUESTION-WAIT"))??"",
            alone=unansweredTexts.FirstOrDefault(t=>!t.Contains("QUESTION-YES") && !t.Contains("QUESTION-WAIT"))??"";
        Expect(unansweredTexts.Length==3 && mixed.Contains("問答（1則；未取得回答1則）") && mixed.Contains("（未取得回答）REFUSED-X https://example.com/usage [路徑]") &&
               mixed.Contains("ANSWER-T") && mixed.Contains("QUESTION-NO") && mixed.IndexOf("QUESTION-NO",StringComparison.Ordinal)<mixed.IndexOf("QUESTION-YES",StringComparison.Ordinal) &&
               !mixed.Contains("Someone") && alone.Contains("問答（0則；未取得回答1則）") && alone.Contains("（未取得回答）REFUSED-X") &&
               waited.Contains("問答（0則；未取得回答1則）") && waited.Contains("還沒有回答") && !waited.Contains("ANSWER-LATE"),
               "Transcript without the questions that got no answer");
        // With a folder set, a duel that ends without a question is promised no transcript, and the next duel says none
        // was written; once a question is in, the end note speaks of the transcript. The window is never shown.
        string notesTo=Path.Combine(dir,"llm-notes");
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>"ANSWER-N",()=>"R-N",()=>notesTo)){
            var session=hub.Session(gamePid);
            using(var form=new AdvisorForm(hub,session)){
                session.Form=form;
                Func<string> shown=()=>((System.Windows.Forms.TextBox)typeof(AdvisorForm).GetField("log",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(form)).Text;
                hub.Snapshot(recordBoard("n1"));
                hub.Event(gamePid,"n1","end");
                bool quiet=session.Kept && shown().Contains("有提問的話") && !shown().Contains("對話紀錄會存到設定的資料夾");
                hub.Snapshot(recordBoard("n2"));
                Expect(quiet && shown().Contains("沒有產生對話紀錄") && !Directory.Exists(notesTo),"A duel without a question was promised a transcript");
            }
            Expect(hub.Ask(session,"QUESTION-N") && SpinWait.SpinUntil(()=>!session.Busy,5000) &&
                   AdvisorHub.EndNote(session).Contains("對話紀錄會存到設定的資料夾"),"End note after a question does not mention the transcript");
        }
        // The window's buttons follow AdvisorHub.CanAsk: off until the duel's first board is in, on once it is. The window
        // is never shown here (no Toggle), so it does not look for the game's window.
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>"ANSWER-K",()=>"R-K")){
            hub.Event(gamePid,"k1","begin");
            var session=hub.Session(gamePid);
            using(var form=new AdvisorForm(hub,session)){
                session.Form=form;
                Func<string,bool> on=name=>((System.Windows.Forms.Button)typeof(AdvisorForm).GetField(name,BindingFlags.NonPublic|BindingFlags.Instance).GetValue(form)).Enabled;
                Expect(!on("send") && !on("next"),"Advice buttons on before the duel's first board");
                hub.Snapshot(new AdvisorSnapshot{Pid=gamePid,Seat=0,Turn=1,Phase=1,MyTurn=true,Duel="k1",Deck="DECK-K",Situation="BOARD-K",Received=DateTime.Now});
                Expect(on("send") && on("next"),"Advice buttons off with the duel's board in");
                // A dialog of the launcher open on the same thread (here one that closes itself once shown): the panel,
                // shown far off the screen, still takes clicks.
                form.Location=new System.Drawing.Point(-4000,-4000);form.Show();
                bool during=false;
                using(var dialog=new System.Windows.Forms.Form{StartPosition=System.Windows.Forms.FormStartPosition.Manual,
                    Location=new System.Drawing.Point(-4000,-3000),ShowInTaskbar=false}){
                    dialog.Shown+=(s,e)=>{during=form.Clickable;dialog.Close();};
                    dialog.ShowDialog();
                }
                Expect(during && form.Clickable,"Advice panel disabled by a dialog of the launcher");
                // An answer still being written stands at the end of the log until anything else is added.
                var shownLog=(System.Windows.Forms.TextBox)typeof(AdvisorForm).GetField("log",BindingFlags.NonPublic|BindingFlags.Instance).GetValue(form);
                string before=shownLog.Text;
                form.Preview("PART-1");form.Preview("PART-1 PART-2");
                bool previewed=shownLog.Text.EndsWith("PART-1 PART-2") && shownLog.Text.Contains(AdvisorForm.PreviewNote) && shownLog.Text.IndexOf("PART-1",StringComparison.Ordinal)==shownLog.Text.LastIndexOf("PART-1",StringComparison.Ordinal);
                form.Preview("");
                bool gone=shownLog.Text==before;
                form.Preview("PART-3");form.ShowAnswer("DONE-K",null,"R-K",AdvisorHub.Stats(3,null));
                Expect(previewed && gone && !shownLog.Text.Contains("PART-3") && !shownLog.Text.Contains(AdvisorForm.PreviewNote) && shownLog.Text.EndsWith("DONE-K"+Environment.NewLine+"（耗時3秒）"),"Advice preview left in the log");
                form.Hide();
            }
        }
        // The pipe: well-formed board messages reach the advice window, anything else is refused, a second gateway cannot
        // take the name, and only this user is let in.
        string pipe="YGO-LAN-LLM-test-"+Guid.NewGuid().ToString("N");
        const string snapshot="{\"type\":\"advisor-snapshot\",\"pid\":77,\"duel\":\"0a1b\",\"seat\":1,\"turn\":5,\"phase\":2,\"myTurn\":false,\"deck\":\"D\",\"situation\":\"S\"}";
        var sink=new SinkProbe();
        using(var gateway=new LlmGateway(pipe,sink)){
            Expect(gateway.Problem==null,"Gateway did not start: "+gateway.Problem);
            Expect(Equals(LlmJson.Parse(gateway.Handle(snapshot))["ok"],true) && sink.Snapshots.Count==1 && sink.Snapshots[0].Pid==77 &&
                   sink.Snapshots[0].Seat==1 && sink.Snapshots[0].Turn==5 && !sink.Snapshots[0].MyTurn && sink.Snapshots[0].Situation=="S","Gateway snapshot");
            Expect(Equals(LlmJson.Parse(gateway.Handle("{\"type\":\"advisor-event\",\"pid\":77,\"duel\":\"0a1b\",\"event\":\"toggle\"}"))["ok"],true) &&
                   sink.Events.SequenceEqual(new[]{"77|0a1b|toggle"}),"Gateway event");
            foreach(var bad in new[]{"{\"type\":\"decide\",\"system\":\"S\",\"prompt\":\"P\",\"timeoutMs\":5000}","{broken",
                    snapshot.Replace("\"seat\":1","\"seat\":2"),snapshot.Replace("0a1b","../x"),snapshot.Replace("\"turn\":5","\"turn\":\"5\""),
                    "{\"type\":\"advisor-event\",\"pid\":77,\"duel\":\"0a1b\",\"event\":\"play\"}"})
                Expect(Equals(LlmJson.Parse(gateway.Handle(bad))["ok"],false),"Malformed message accepted: "+bad);
            Expect(sink.Snapshots.Count==1 && sink.Events.Count==1,"A refused message reached the advice window");
            using(var client=new NamedPipeClientStream(".",pipe,PipeDirection.InOut)){
                client.Connect(3000);
                var rules=client.GetAccessControl().GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
                var me=WindowsIdentity.GetCurrent().User;var network=new SecurityIdentifier(WellKnownSidType.NetworkSid,null);
                Expect(rules.Count==2 && rules.Any(r=>r.IdentityReference.Equals(me) && r.AccessControlType==AccessControlType.Allow) &&
                       rules.Any(r=>r.IdentityReference.Equals(network) && r.AccessControlType==AccessControlType.Deny &&
                                    (r.PipeAccessRights&PipeAccessRights.ReadWrite)==PipeAccessRights.ReadWrite) &&
                       rules.All(r=>!r.IsInherited),"Gateway pipe admits other accounts or network logons");
                var data=Encoding.UTF8.GetBytes(snapshot+"\n");client.Write(data,0,data.Length);client.Flush();
                // Connect bounds only the connection: a gateway that keeps the pipe open without answering fails here.
                var pipeReader=new StreamReader(client,new UTF8Encoding(false));
                var pipeReply=System.Threading.Tasks.Task.Run(()=>pipeReader.ReadLine());
                string line=pipeReply.Wait(5000)?pipeReply.Result:null;
                Expect(line!=null && Equals(LlmJson.Parse(line)["ok"],true) && sink.Snapshots.Count==2,"Gateway pipe round trip");
            }
            using(var twin=new LlmGateway(pipe,sink))Expect(twin.Problem!=null,"Second gateway took over the pipe name");
        }
        // A request line past the limit is refused also when the chunk holding its end carries it over.
        var longLine=Enumerable.Repeat((byte)'a',LlmGateway.MaxRequestBytes+2).ToArray();longLine[longLine.Length-1]=(byte)'\n';
        Expect(LlmGateway.ReadLine(new MemoryStream(longLine))=="" && LlmGateway.ReadLine(new MemoryStream(Encoding.UTF8.GetBytes("{}\n")))=="{}",
               "Gateway request size limit");
        // Order over the pipe: the game sends one message per connection, one at a time. A connection whose line comes
        // late is not overtaken by the one accepted after it. One that sends no line is passed over after TurnMs, and a
        // line it sends later is refused: handled then, it would come behind the message sent after it.
        string orderPipe="YGO-LAN-LLM-test-"+Guid.NewGuid().ToString("N");
        var orderSink=new SinkProbe();
        Func<string,byte[]> evBytes=evName=>Encoding.UTF8.GetBytes("{\"type\":\"advisor-event\",\"pid\":77,\"duel\":\"0a1b\",\"event\":\""+evName+"\"}\n");
        Func<NamedPipeClientStream,bool> answered=conn=>{
            var replyTask=System.Threading.Tasks.Task.Run(()=>new StreamReader(conn,new UTF8Encoding(false)).ReadLine());
            return replyTask.Wait(5000) && replyTask.Result!=null && Equals(LlmJson.Parse(replyTask.Result)["ok"],true);
        };
        using(var orderGateway=new LlmGateway(orderPipe,orderSink){TurnMs=1500}){
            using(var heldConn=new NamedPipeClientStream(".",orderPipe,PipeDirection.InOut))
            using(var nextConn=new NamedPipeClientStream(".",orderPipe,PipeDirection.InOut)){
                byte[] beginBytes=evBytes("begin"),endBytes=evBytes("end");
                heldConn.Connect(3000);heldConn.Write(beginBytes,0,beginBytes.Length-8);heldConn.Flush();
                nextConn.Connect(3000);nextConn.Write(endBytes,0,endBytes.Length);nextConn.Flush();
                Thread.Sleep(300);
                bool heldBack=orderSink.Events.Count==0;
                heldConn.Write(beginBytes,beginBytes.Length-8,8);heldConn.Flush();
                Expect(answered(heldConn) && answered(nextConn) && heldBack && orderSink.Events.SequenceEqual(new[]{"77|0a1b|begin","77|0a1b|end"}),
                       "A message overtook the one sent before it over the gateway pipe");
            }
            using(var silentConn=new NamedPipeClientStream(".",orderPipe,PipeDirection.InOut))
            using(var lastConn=new NamedPipeClientStream(".",orderPipe,PipeDirection.InOut)){
                byte[] toggleBytes=evBytes("toggle"),lateBytes=evBytes("begin");
                silentConn.Connect(3000);
                lastConn.Connect(3000);lastConn.Write(toggleBytes,0,toggleBytes.Length);lastConn.Flush();
                Expect(answered(lastConn) && orderSink.Events.Last()=="77|0a1b|toggle","A connection that sent nothing held up the gateway pipe");
                silentConn.Write(lateBytes,0,lateBytes.Length);silentConn.Flush();
                var lateReply=System.Threading.Tasks.Task.Run(()=>new StreamReader(silentConn,new UTF8Encoding(false)).ReadLine());
                Expect(lateReply.Wait(5000) && lateReply.Result!=null && Equals(LlmJson.Parse(lateReply.Result)["ok"],false) &&
                       orderSink.Events.Count==3 && orderSink.Events.Last()=="77|0a1b|toggle","A line sent after its turn had passed was handled behind the message sent after it");
            }
        }
        // A message whose handling outlasts TurnMs is still not overtaken: the one behind it waits for it to finish.
        string slowPipe="YGO-LAN-LLM-test-"+Guid.NewGuid().ToString("N");
        var slowSink=new SinkProbe{Hold=held=>{if(held=="begin")Thread.Sleep(900);}};
        using(var slowGateway=new LlmGateway(slowPipe,slowSink){TurnMs=300})
        using(var firstConn=new NamedPipeClientStream(".",slowPipe,PipeDirection.InOut))
        using(var secondConn=new NamedPipeClientStream(".",slowPipe,PipeDirection.InOut)){
            byte[] slowBegin=evBytes("begin"),slowEnd=evBytes("end");
            firstConn.Connect(3000);firstConn.Write(slowBegin,0,slowBegin.Length);firstConn.Flush();
            secondConn.Connect(3000);secondConn.Write(slowEnd,0,slowEnd.Length);secondConn.Flush();
            Expect(answered(firstConn) && answered(secondConn) && slowSink.Events.SequenceEqual(new[]{"77|0a1b|begin","77|0a1b|end"}),
                   "A message overtook one that was still being handled over the gateway pipe");
        }
        // A settings file that holds no settings is not read as "do not save transcripts".
        string damagedProfile=Path.Combine(dir,"llm-damaged");Directory.CreateDirectory(damagedProfile);
        File.WriteAllText(Path.Combine(damagedProfile,"llm.json"),"{\"transcripts\":\"C:\\\\kept\"}");
        bool intact=LlmSettings.TranscriptFolder(damagedProfile)==@"C:\kept";
        File.WriteAllText(Path.Combine(damagedProfile,"llm.json"),"{\"transcripts\":");
        bool refusedDamaged=false;
        try{LlmSettings.TranscriptFolder(damagedProfile);}catch(InvalidDataException){refusedDamaged=true;}
        Expect(intact && refusedDamaged && LlmSettings.Load(damagedProfile).Transcripts=="","Damaged settings read as a choice not to save transcripts");
        // A redirect is not followed with our headers: the API key must not reach the address it names.
        var origin=new TcpListener(IPAddress.Loopback,0);var elsewhere=new TcpListener(IPAddress.Loopback,0);origin.Start();elsewhere.Start();
        try{
            int there=((IPEndPoint)elsewhere.LocalEndpoint).Port;
            var redirect=System.Threading.Tasks.Task.Run(()=>{
                using(var c=origin.AcceptTcpClient())using(var s=c.GetStream()){
                    var r=new StreamReader(s,Encoding.ASCII);while(!string.IsNullOrEmpty(r.ReadLine())){}
                    var answer=Encoding.ASCII.GetBytes("HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:"+there+"/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    s.Write(answer,0,answer.Length);
                }
            });
            var moved=LlmProviders.Send("GET","http://127.0.0.1:"+((IPEndPoint)origin.LocalEndpoint).Port+"/",
                new Dictionary<string,string>{{"x-api-key","sk-fixture"}},null,"application/json",null,5000);
            Expect(redirect.Wait(5000) && moved.Status==307 && !elsewhere.Pending(),"A redirect carried the API key to another address");
        }finally{origin.Stop();elsewhere.Stop();}
        // A child that never reads its input cannot hold a Claude Code question past its time limit, even with an input
        // larger than the pipe's buffer.
        var stall=new System.Diagnostics.ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--stall-fixture"){UseShellExecute=false,
            CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        var stallClock=System.Diagnostics.Stopwatch.StartNew();bool stallDone;string stallOut,stallErr;
        bool stallEnded;
        using(var p=System.Diagnostics.Process.Start(stall)){
            stallDone=LlmClaudeCode.Finish(p,new string('x',1<<20),2000,out stallOut,out stallErr);
            stallEnded=p.WaitForExit(5000);
            if(!stallEnded)try{p.Kill();}catch(Exception){}
        }
        Expect(!stallDone && stallEnded && stallClock.ElapsedMilliseconds<20000,"Claude Code wait outlived its time limit, or left its child running");
        // A child that reads its input gets all of it, and its whole output comes back.
        var echo=new System.Diagnostics.ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--echo-fixture"){UseShellExecute=false,
            CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=new UTF8Encoding(false)};
        string echoIn=string.Concat(Enumerable.Repeat("a line of input\n",20000)),echoOut,echoErr;bool echoDone;
        using(var p=System.Diagnostics.Process.Start(echo))echoDone=LlmClaudeCode.Finish(p,echoIn,20000,out echoOut,out echoErr);
        Expect(echoDone && echoOut==echoIn,"Claude Code input or output cut short");
        // The advice panel slides only inside the game's client area, and its spot carries over to a resized game window.
        Func<int,int,System.Drawing.Point> xy=(x,y)=>new System.Drawing.Point(x,y);
        var area=new System.Drawing.Rectangle(100,50,1280,720);var panel=new System.Drawing.Size(440,576);
        Expect(AdvisorForm.Inside(xy(-500,-500),panel,area)==xy(100,50) && AdvisorForm.Inside(xy(5000,5000),panel,area)==xy(940,194) &&
               AdvisorForm.Inside(xy(0,0),new System.Drawing.Size(2000,900),area)==xy(100,50),"Advice panel left the game area");
        Expect(AdvisorForm.At(AdvisorForm.Spot(xy(940,194),panel,area),panel,new System.Drawing.Rectangle(0,0,1920,1080))==xy(1480,504) &&
               AdvisorForm.At(AdvisorForm.Spot(xy(300,120),panel,area),panel,area)==xy(300,120),"Advice panel spot");
        // Its height follows the game window: four fifths of the client height, at most 1000, at least the minimum. A client
        // below the minimum puts the panel on the screen (here a 300-pixel client at the bottom of a 1440-pixel screen).
        Expect(AdvisorForm.Fit(720,360)==576 && AdvisorForm.Fit(1440,360)==1000 && AdvisorForm.Fit(400,360)==360,"Advice panel height");
        Expect(AdvisorForm.Refit(720,1440,false,360)==576 && AdvisorForm.Refit(720,720,false,360)==0 && AdvisorForm.Refit(720,1440,true,360)==0,
               "Advice panel height after a resize of the game window");
        // A panel that fits its client stays put, also where the client hangs over the screen's edge; one taller or wider
        // than its client is moved onto the screen.
        var screen=new System.Drawing.Rectangle(0,0,2560,1440);var low=new System.Drawing.Rectangle(600,1130,1280,300);var tall=new System.Drawing.Size(440,360);
        Expect(AdvisorForm.Reachable(AdvisorForm.At(new System.Drawing.PointF(1,1),tall,low),tall,low,screen)==xy(1440,1080) &&
               AdvisorForm.Reachable(xy(940,194),panel,area,screen)==xy(940,194) &&
               AdvisorForm.Reachable(xy(2340,194),panel,new System.Drawing.Rectangle(1500,50,1280,720),screen)==xy(2340,194) &&
               AdvisorForm.Reachable(xy(2400,50),panel,new System.Drawing.Rectangle(2400,50,300,720),screen)==xy(2120,50),"Advice panel off the screen");
        Console.WriteLine("LLM advice checks passed");
    }
    // More of the advice window's hub: what happens to a question that is out. In a method of its own, as CheckLlm has
    // no free local names left.
    static void CheckAdvice(string dir){
        int gamePid=System.Diagnostics.Process.GetCurrentProcess().Id;
        Func<string,AdvisorSnapshot> board=duel=>new AdvisorSnapshot{Pid=gamePid,Seat=0,Turn=3,Phase=2,MyTurn=true,Duel=duel,Deck="DECK-V",Situation="BOARD-"+duel,Received=DateTime.Now};
        Func<string,string[]> saved=folder=>Directory.Exists(folder)?Directory.GetFiles(folder,"YGO-LLM-*.txt"):new string[0];
        // Working notes a model wrote into the reply under a thinking tag are not shown (met 2026-12-11: the tag, notes
        // in English, then the answer, with no closing tag). Any other reply is unchanged.
        Expect(AdvisorPrompt.Final("<thinking_mode>\nAnswer: first action is Normal Summon. Keep short.\n\nNote the effect activates.最適合先動的是「阿盧緋爾」。\n1. 通常召喚。")=="最適合先動的是「阿盧緋爾」。\n1. 通常召喚。","Draft notes without a closing tag are dropped");
        Expect(AdvisorPrompt.Final("<thinking_mode>\nKeep it short.\n\n1000 LP即可發動。\n1. 支付1.5倍")=="1000 LP即可發動。\n1. 支付1.5倍","An answer that opens with a number keeps it");
        Expect(AdvisorPrompt.Final("<thinking_mode>\nplan\nStep 1.通常召喚")=="Step 1.通常召喚" && AdvisorPrompt.Final("<thinking_mode>\nEnglish only")=="<thinking_mode>\nEnglish only","Draft notes boundary");
        Expect(AdvisorPrompt.Final("<thinking>notes 草稿</thinking>\n\n操作順序：\n1. A")=="操作順序：\n1. A","Draft notes up to the closing tag are dropped");
        Expect(AdvisorPrompt.Final("操作順序：\n1. 發動<thinking>不是標籤")=="操作順序：\n1. 發動<thinking>不是標籤","A tag later in the answer is left alone");
        Expect(AdvisorPrompt.Final("<thinking_mode>\nonly notes, no answer")=="<thinking_mode>\nonly notes, no answer","A reply with nothing after the notes is kept");
        Expect(AdvisorPrompt.Final("<think>草稿</think>   ")=="<think>草稿</think>   " && AdvisorPrompt.Final(null)==null,"A reply that is only notes is kept");
        string draftDir=Path.Combine(dir,"llm-draft");
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>"<thinking_mode>\nplan in English\n先通常召喚。",()=>"R-D",()=>draftDir)){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("d1"));
            Expect(hub.Ask(session,"QUESTION-D1") && SpinWait.SpinUntil(()=>!session.Busy,5000),"Draft question");
            Expect(session.History.Count==1 && session.History[0].Answer=="先通常召喚。","The answer is stored without the draft notes");
        }
        // The transcript folder setting cannot be read when a duel ends (the settings file is held by another program):
        // the folder of the last read that worked is used, so the conversation is kept open and saved, not deleted. A
        // folder saved in the settings dialog counts as that read: turned off there, the next duel is deleted.
        string unread=Path.Combine(dir,"llm-unread");bool unreadable=false;
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>"ANSWER-U",()=>"R-U",()=>{if(unreadable)throw new IOException("fixture: settings file in use");return unread;})){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("u1"));
            Expect(hub.Ask(session,"QUESTION-U1") && SpinWait.SpinUntil(()=>!session.Busy,5000),"Transcript question");
            unreadable=true;
            hub.Event(gamePid,"u1","end");
            Expect(session.Kept && !session.Closed,"Duel not kept open though its folder had been read when it began");
            hub.Snapshot(board("u2"));
            Expect(saved(unread).Length==1 && File.ReadAllText(saved(unread)[0],Encoding.UTF8).Contains("QUESTION-U1"),
                   "Conversation deleted because the folder setting could not be read");
            Expect(hub.Ask(session,"QUESTION-U2") && SpinWait.SpinUntil(()=>!session.Busy,5000),"Transcript question");
            hub.FolderSaved("");
            hub.Event(gamePid,"u2","end");
            Expect(session.Closed && saved(unread).Length==1,"Transcript written to a folder the settings dialog had turned off");
        }
        // Cancel: the question that is out is recorded as unanswered, its call is told to stop (the answerer reads the
        // switch on its own thread, as a route does), and the next question goes out at once. The cancelled question's
        // late answer touches nothing: the question after it is still out, and nothing more is recorded.
        var context=new InlineContext();
        var release=new ManualResetEventSlim(false);var stopSeen=new ManualResetEventSlim(false);var second=new ManualResetEventSlim(false);
        var entered=new ManualResetEventSlim(false);
        using(var hub=new AdvisorHub(context,()=>(sys,p,t)=>{
                if(p.EndsWith("QUESTION-A")){
                    entered.Set();
                    if(SpinWait.SpinUntil(()=>LlmCall.Cancelled,5000))stopSeen.Set();
                    release.Wait(5000);return "ANSWER-A-LATE";
                }
                second.Wait(5000);return "ANSWER-B";
            },()=>"R-C")){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("c1"));
            Expect(!hub.Cancel(session) && hub.Ask(session,"QUESTION-A") && session.Busy && !hub.Ask(session,"QUESTION-X"),"Cancel fixture question");
            Expect(entered.Wait(5000) && hub.Cancel(session) && !session.Busy && !hub.Cancel(session) && stopSeen.Wait(5000),"Cancel left the question out, or its call was not told to stop");
            Expect(session.Record.Count==1 && session.Record[0].Question=="QUESTION-A" && session.Record[0].Answer==null &&
                   session.Record[0].Error==LlmCall.CancelledText && session.History.Count==0,"Cancelled question not recorded as unanswered");
            Expect(hub.Ask(session,"QUESTION-B") && session.Busy,"No question taken right after a cancel");
            int before=context.Posted;
            release.Set();
            Expect(SpinWait.SpinUntil(()=>context.Posted>before,5000) && session.Busy && session.Record.Count==1 && session.History.Count==0,
                   "A cancelled question's late answer was kept, or freed the question asked after it");
            second.Set();
            Expect(SpinWait.SpinUntil(()=>!session.Busy,5000) && session.Record.Count==2 && session.History.Count==1 && session.History[0].Answer=="ANSWER-B",
                   "Question asked after a cancel not answered");
        }
        // A duel that ended without a folder waits for the question that is out; cancelling that question closes it.
        var held=new ManualResetEventSlim(false);
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>{held.Wait(5000);return "ANSWER-H";},()=>"R-H")){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("h1"));
            Expect(hub.Ask(session,"QUESTION-H"),"Cancel fixture question");
            hub.Event(gamePid,"h1","end");
            Expect(session.Ended && !session.Closed && session.Busy,"Duel closed before its pending answer");
            Expect(hub.Cancel(session) && session.Closed && !session.Busy,"Cancel did not close a duel that waited only for its last answer");
            held.Set();
        }
        // The same duel, not cancelled: the window said it was waiting for the last answer, so the answer is handed to
        // the window after the conversation is cleared, and nothing of it is kept (the window itself is not built here).
        var lastHeld=new ManualResetEventSlim(false);
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>{lastHeld.Wait(5000);return "ANSWER-LAST";},()=>"R-L")){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("l1"));
            Expect(hub.Ask(session,"QUESTION-LAST"),"Last answer fixture question");
            hub.Event(gamePid,"l1","end");
            lastHeld.Set();
            Expect(SpinWait.SpinUntil(()=>session.LateShown,5000) && session.Closed && session.History.Count==0 && session.Record.Count==0,"Duel not closed by its last answer");
            hub.Event(gamePid,"l2","begin");
            Expect(!session.LateShown && !session.Closed && session.History.Count==0 && session.Record.Count==0,"The last answer of an ended duel outlived the next duel's start");
        }
        // A message queued before the hub was disposed and run after it opens no session.
        var queued=new DeferredContext();
        var disposedHub=new AdvisorHub(queued,()=>(sys,p,t)=>"ANSWER-Q",()=>"R-Q");
        disposedHub.Snapshot(board("q1"));
        disposedHub.Event(gamePid,"q1","toggle");
        disposedHub.Dispose();
        queued.Run();
        Expect(disposedHub.Sessions==0,"A message run after the hub was disposed opened a session");
        Expect(AdvisorForm.Wide(440,400,360)==400 && AdvisorForm.Wide(440,300,360)==360 && AdvisorForm.Wide(440,1280,360)==440,"Advice panel default width in a narrow game window");
        // A question given up is marked at once, before its call is stopped on another thread: a refusal that arrives in
        // between is not asked again.
        var dropGate=new ManualResetEventSlim(false);var dropEntered=new ManualResetEventSlim(false);int dropAsks=0;
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>{
                Interlocked.Increment(ref dropAsks);dropEntered.Set();dropGate.Wait(5000);
                throw new LlmException("fixture refusal",false,true);},()=>"R-X")){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("x1"));
            Expect(hub.Ask(session,"QUESTION-X") && dropEntered.Wait(5000),"Dropped question fixture");
            Expect(hub.Cancel(session),"Dropped question cancel");
            dropGate.Set();
            Thread.Sleep(300);
            Expect(dropAsks==1,"A cancelled question was asked again after a refusal");
        }
        // A new duel ends the call of a question still out, so the new duel's first question does not wait behind it.
        var oldStopped=new ManualResetEventSlim(false);
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>{
                if(!p.EndsWith("QUESTION-OLD"))return "ANSWER-NEW";
                if(SpinWait.SpinUntil(()=>LlmCall.Cancelled,5000))oldStopped.Set();
                return "ANSWER-OLD";
            },()=>"R-D")){
            var session=hub.Session(gamePid);
            hub.Snapshot(board("d1"));
            Expect(hub.Ask(session,"QUESTION-OLD"),"Cancel fixture question");
            hub.Snapshot(board("d2"));
            Expect(oldStopped.Wait(5000) && hub.Ask(session,"QUESTION-NEW") && SpinWait.SpinUntil(()=>!session.Busy,5000) &&
                   session.History.Count==1 && session.History[0].Answer=="ANSWER-NEW","A question left out by its duel kept running, or held up the next duel's question");
        }
        // The launcher's exit ends a call that is still out before it returns, so no run outlives the launcher.
        var exitStopped=new ManualResetEventSlim(false);var exitHeld=new ManualResetEventSlim(false);var exitReady=new ManualResetEventSlim(false);
        using(var hub=new AdvisorHub(new InlineContext(),()=>(sys,p,t)=>{
                LlmCall.Token.Register(()=>exitStopped.Set());
                exitReady.Set();exitHeld.Wait(5000);return "ANSWER-E";
            },()=>"R-E")){
            hub.Snapshot(board("e1"));
            Expect(hub.Ask(hub.Session(gamePid),"QUESTION-E") && exitReady.Wait(5000),"Cancel fixture question");
        }
        // Read without waiting: the switch has to be thrown by the time Dispose is back.
        bool atExit=exitStopped.IsSet;
        exitHeld.Set();
        Expect(atExit,"A question still out was left running at the launcher's exit");
        // Routes. A cancelled question ends a Claude Code run that would sit out its time limit (the child never reads its
        // input and sleeps for 30 seconds), and aborts an HTTPS call the service never answers; both say it was cancelled.
        var stall=new System.Diagnostics.ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--stall-fixture"){UseShellExecute=false,
            CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        var clock=System.Diagnostics.Stopwatch.StartNew();string stallOut=null,stallErr=null;bool stallExited;
        using(var stop=new CancellationTokenSource())using(var child=System.Diagnostics.Process.Start(stall)){
            stop.CancelAfter(300);
            stallExited=LlmCall.Run(stop.Token,()=>LlmClaudeCode.Finish(child,"INPUT",25000,out stallOut,out stallErr));
            Expect(stallExited && child.HasExited && clock.ElapsedMilliseconds<15000,"A cancelled question left its Claude Code run going");
        }
        var silent=new TcpListener(IPAddress.Loopback,0);silent.Start();
        try{
            clock.Restart();string said=null;
            using(var stop=new CancellationTokenSource()){
                stop.CancelAfter(300);
                try{LlmCall.Run(stop.Token,()=>LlmProviders.Send("POST","http://127.0.0.1:"+((IPEndPoint)silent.LocalEndpoint).Port+"/",null,"application/json","application/json","{}",25000));}
                catch(LlmException e){said=e.Message;}
            }
            Expect(said==LlmCall.CancelledText && clock.ElapsedMilliseconds<15000,"A cancelled question left its HTTPS call waiting: "+said);
            // Without a switch (the settings dialog's connection test) the same call runs to its own time limit.
            clock.Restart();
            Expect(Throws(()=>LlmProviders.Send("POST","http://127.0.0.1:"+((IPEndPoint)silent.LocalEndpoint).Port+"/",null,"application/json","application/json","{}",1500),false,"逾時") &&
                   !LlmCall.Cancelled && clock.ElapsedMilliseconds>=1000,"A call without a cancel switch did not run to its time limit");
        }finally{silent.Stop();}
        Console.WriteLine("LLM advice hub checks passed");
    }
    static void CheckChatGpt(string dir){
        string profile=Path.Combine(dir,"chatgpt-profile");
        // PKCE (RFC 7636 appendix B) and the authorization request for a first registration and a returning account.
        Expect(LlmChatGpt.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")=="E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM","PKCE challenge");
        Func<string,Dictionary<string,string>> query=url=>LlmChatGpt.Query(url.Substring(url.IndexOf('?')+1));
        var fresh=LlmChatGpt.Begin(null,"http://127.0.0.1:1455/auth/callback",false);
        var q=query(LlmChatGpt.Authorization(fresh,"urn:uuid:host"));
        Expect(q["client_id"]=="dynamic_agent_client" && q["agent_name_hint"]=="YGO-LAN" && q["ext_agent_host_id"]=="urn:uuid:host" &&
               q["code_challenge"]==LlmChatGpt.Challenge(fresh.Verifier) && q["code_challenge_method"]=="S256" && q["scope"]==LlmChatGpt.Scope &&
               q["resource"]==LlmChatGpt.Resource && q["redirect_uri"]==fresh.RedirectUri && q["state"]==fresh.State && q["nonce"]==fresh.Nonce &&
               q["response_type"]=="code" && !q.ContainsKey("login_hint") && !q.ContainsKey("prompt") && !q.ContainsKey("id_token_hint"),"First authorization request");
        var again=LlmChatGpt.Begin(new ChatGptAccount{ClientId="oaiapp_fixture",Subject="user-1",Email="player@example.test"},fresh.RedirectUri,true);
        var q2=query(LlmChatGpt.Authorization(again,"urn:uuid:host"));
        Expect(q2["client_id"]=="oaiapp_fixture" && q2["login_hint"]=="player@example.test" && q2["prompt"]=="consent" && !q2.ContainsKey("agent_name_hint") &&
               again.State!=fresh.State && again.Verifier!=fresh.Verifier && again.Nonce!=fresh.Nonce,"Returning authorization request");
        // The callback: this attempt's state first, then the OAuth error, then the issued client id.
        string issued;
        Expect(LlmChatGpt.Code("code=abc&scope=openid&state="+fresh.State+"&client_id=oaiapp_new",fresh,out issued)=="abc" && issued=="oaiapp_new" &&
               LlmChatGpt.Code("code=x&state="+again.State,again,out issued)=="x" && issued=="oaiapp_fixture","Valid callback rejected");
        Expect(Throws(()=>LlmChatGpt.Code("code=abc&state=other&client_id=oaiapp_new",fresh,out issued),true,"不符") &&
               Throws(()=>LlmChatGpt.Code("error=access_denied&state="+fresh.State,fresh,out issued),true,"拒絕授權") &&
               Throws(()=>LlmChatGpt.Code("code=abc&state="+fresh.State,fresh,out issued),true,"用戶端代號") &&
               Throws(()=>LlmChatGpt.Code("code=abc&state="+fresh.State+"&client_id=dynamic_agent_client",fresh,out issued),true,"用戶端代號") &&
               Throws(()=>LlmChatGpt.Code("code=abc&state="+again.State+"&client_id=oaiapp_other",again,out issued),true,"另一個") &&
               Throws(()=>LlmChatGpt.Code("code=abc&code=def&state="+fresh.State+"&client_id=oaiapp_new",fresh,out issued),true,"重複"),"Wrong or incomplete callback accepted");
        // ID token: RS256 by the single JWKS key with its kid (2048 bits or more), then issuer, audience, expiry and nonce.
        long now=LlmChatGpt.Now();
        using(var rsa=new RSACng(2048))using(var weak=new RSACng(1024)){
            Func<RSA,string,string> jwk=(key,kid)=>{
                var p=key.ExportParameters(false);
                return LlmJson.Write(LlmJson.O("kty","RSA","kid",kid,"use","sig","alg","RS256","n",LlmChatGpt.Base64Url(p.Modulus),"e",LlmChatGpt.Base64Url(p.Exponent)));
            };
            string jwks="{\"keys\":["+jwk(rsa,"k1")+","+jwk(weak,"k2")+"]}";
            Func<RSA,string,Dictionary<string,object>,string> sign=(key,kid,claims)=>{
                string head=LlmChatGpt.Base64Url(Encoding.UTF8.GetBytes(LlmJson.Write(LlmJson.O("alg","RS256","kid",kid,"typ","JWT"))))+"."+
                    LlmChatGpt.Base64Url(Encoding.UTF8.GetBytes(LlmJson.Write(claims)));
                return head+"."+LlmChatGpt.Base64Url(key.SignData(Encoding.ASCII.GetBytes(head),HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1));
            };
            Func<Dictionary<string,object>> fixture=()=>LlmJson.O("iss",LlmChatGpt.Issuer,"aud","oaiapp_new","sub","user-1","email","player@example.test",
                "nonce",fresh.Nonce,"iat",now,"exp",now+3600);
            Func<string,object,string> changed=(name,value)=>{var c=fixture();c[name]=value;return sign(rsa,"k1",c);};
            Func<string,bool> rejected=token=>Throws(()=>LlmChatGpt.ValidateIdToken(token,jwks,"oaiapp_new",fresh.Nonce,now),true,null);
            string good=sign(rsa,"k1",fixture());
            // A signature that differs for certain: its first character, so its first byte. (Other last characters
            // could be the ones the token already ends in.)
            int signatureAt=good.LastIndexOf('.')+1;
            string altered=good.Substring(0,signatureAt)+(good[signatureAt]=='A'?'B':'A')+good.Substring(signatureAt+1);
            Expect(Equals(LlmChatGpt.ValidateIdToken(good,jwks,"oaiapp_new",fresh.Nonce,now)["sub"],"user-1") &&
                   Equals(LlmChatGpt.ValidateIdToken(changed("exp",now-60),jwks,"oaiapp_new",fresh.Nonce,now)["sub"],"user-1"),"Valid ID token rejected");
            Expect(rejected(changed("nonce","other")) && rejected(changed("aud","oaiapp_other")) && rejected(changed("iss","https://example.test")) &&
                   rejected(changed("azp","oaiapp_other")) && rejected(changed("exp",now-LlmChatGpt.SkewSeconds-10)) && rejected(sign(weak,"k2",fixture())) &&
                   rejected(sign(rsa,"k9",fixture())) && altered!=good && rejected(altered) &&
                   rejected("eyJhbGciOiJub25lIn0."+good.Split('.')[1]+"."),"Bad ID token accepted");
            // Code exchange: plan use only when chatgpt.tokens.use.direct was granted; a re-sign-in must be the same account.
            Func<string,LlmProviders.HttpReply> tokens=scope=>new LlmProviders.HttpReply{Status=200,Body=LlmJson.Write(LlmJson.O("access_token","at-fixture-0001",
                "refresh_token","rt-fixture-0001","id_token",good,"token_type","Bearer","expires_in",3600,"scope",scope,"earliest_refresh_at",now+3000))};
            var signedIn=LlmChatGpt.Complete(fresh,"oaiapp_new",tokens(LlmChatGpt.Scope),jwks,now);
            var declined=LlmChatGpt.Complete(fresh,"oaiapp_new",tokens("openid profile email offline_access resource.invoke"),jwks,now);
            Expect(signedIn.Plan && signedIn.Email=="player@example.test" && signedIn.ExpiresAt==now+3600 && signedIn.EarliestRefreshAt==now+3000 &&
                   declined.SignedIn && !declined.Plan,"Plan permission from the granted scope");
            // The settings dialog saves or tests the route only with an account that is signed in and has the plan scope.
            Expect(LlmSettingsForm.AccountProblem(signedIn)==null && LlmSettingsForm.AccountProblem(declined).Contains("未授權") &&
                   LlmSettingsForm.AccountProblem(null).Contains("已登入") && LlmSettingsForm.AccountProblem(new ChatGptAccount{ClientId="oaiapp_out"}).Contains("已登入"),
                   "ChatGPT route accepted without a signed-in account that has the plan scope");
            var other=LlmChatGpt.Begin(new ChatGptAccount{ClientId="oaiapp_new",Subject="someone-else"},fresh.RedirectUri,false);other.Nonce=fresh.Nonce;
            Expect(Throws(()=>LlmChatGpt.Complete(other,"oaiapp_new",tokens(LlmChatGpt.Scope),jwks,now),true,"不同"),"Re-sign-in as another account accepted");
            // Store: DPAPI-encrypted and owner-only; an undecryptable file reads as signed out.
            var state=new ChatGptState{HostId=LlmChatGpt.NewHostId(),Active="oaiapp_new"};state.Accounts.Add(signedIn);
            LlmChatGpt.Save(profile,state);LlmChatGpt.Save(profile,state);
            string file=LlmChatGpt.StorePath(profile),text=File.ReadAllText(file);
            var rules=File.GetAccessControl(file).GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            var back=LlmChatGpt.Load(profile);
            Expect(!text.Contains("fixture-0001") && !text.Contains("player@example") && rules.Count==1 && !rules[0].IsInherited &&
                   rules[0].IdentityReference.Equals(WindowsIdentity.GetCurrent().User) && back.HostId==state.HostId && back.Current!=null &&
                   back.Current.RefreshToken=="rt-fixture-0001" && back.Current.Plan && back.Current.ExpiresAt==now+3600,"ChatGPT credential store");
            string broken=Path.Combine(dir,"chatgpt-broken");Directory.CreateDirectory(broken);
            File.WriteAllText(LlmChatGpt.StorePath(broken),"{\"version\":1,\"protected\":\"AAAA\"}");
            var unread=LlmChatGpt.Load(broken);
            Expect(unread.Accounts.Count==0 && unread.Unreadable && !back.Unreadable,"Undecryptable ChatGPT store not read as signed out");
            // The next save keeps that file aside before writing over it; a later one replaces the kept copy.
            string brokenText=File.ReadAllText(LlmChatGpt.StorePath(broken));
            unread.HostId=LlmChatGpt.NewHostId();LlmChatGpt.Save(broken,unread);
            Expect(File.ReadAllText(LlmChatGpt.KeptPath(broken))==brokenText && !LlmChatGpt.Load(broken).Unreadable && LlmChatGpt.Load(broken).HostId==unread.HostId,
                   "Undecryptable ChatGPT store written over without a kept copy");
            LlmChatGpt.Save(broken,LlmChatGpt.Load(broken));
            Expect(File.ReadAllText(LlmChatGpt.KeptPath(broken))==brokenText,"A readable ChatGPT store was moved aside");
            // The settings dialog names the account it shows: that one answers, and the one in use stays as it was.
            string two=Path.Combine(dir,"chatgpt-two");
            var pair=new ChatGptState{HostId=LlmChatGpt.NewHostId(),Active="oaiapp_new"};pair.Accounts.Add(signedIn);
            pair.Accounts.Add(new ChatGptAccount{ClientId="oaiapp_second",Subject="second",Email="second@example.com",AccessToken="at-fixture-second",RefreshToken="rt-fixture-second",
                ExpiresAt=now+3600,Scopes=signedIn.Scopes});
            LlmChatGpt.Save(two,pair);
            Func<string,string,LlmProviders.HttpReply> unused=(url,form)=>{throw new InvalidOperationException("no refresh expected");};
            Expect(LlmChatGpt.AccessToken(two,5000,()=>now,unused,"oaiapp_second")=="at-fixture-second" && LlmChatGpt.AccessToken(two,5000,()=>now,unused)=="at-fixture-0001" &&
                   LlmChatGpt.Load(two).Active=="oaiapp_new" && Throws(()=>LlmChatGpt.AccessToken(two,5000,()=>now,unused,"oaiapp_gone"),true,"尚未以ChatGPT登入"),
                   "A named ChatGPT account did not answer, or became the one in use");
            // Saving the dialog switches under the lock and hands back the account that was; one that is gone or signed
            // out is refused, and the account that was can be put back whatever its state.
            Expect(LlmChatGpt.SetActive(two,"oaiapp_second")=="oaiapp_new" && LlmChatGpt.Load(two).Active=="oaiapp_second" &&
                   Throws(()=>LlmChatGpt.SetActive(two,"oaiapp_gone"),false,"重新選擇") && LlmChatGpt.Load(two).Active=="oaiapp_second" &&
                   LlmChatGpt.SetActive(two,"oaiapp_new",false,"oaiapp_other")=="oaiapp_second" && LlmChatGpt.Load(two).Active=="oaiapp_second" &&
                   LlmChatGpt.SetActive(two,"",false,"oaiapp_second")=="oaiapp_second" && LlmChatGpt.Load(two).Active=="","ChatGPT account switch on save");
            // A settings file that cannot be reached is not an empty one: a folder in its place throws, a missing one starts empty.
            string blocked=Path.Combine(dir,"llm-blocked");Directory.CreateDirectory(Path.Combine(blocked,"llm.json"));
            bool refused=false;
            try{LlmSettings.TranscriptFolder(blocked);}catch(UnauthorizedAccessException){refused=true;}catch(IOException){refused=true;}
            Expect(refused &&LlmSettings.TranscriptFolder(Path.Combine(dir,"llm-absent"))=="","Unreachable settings file read as empty settings");
            // Refresh: only near expiry, replacing the whole token set; a temporary failure keeps a valid token; an
            // unusable refresh token signs out but keeps the registration.
            var posts=new List<string>();
            Func<int,string,Func<string,string,LlmProviders.HttpReply>> server=(status,content)=>(url,form)=>{posts.Add(url+"?"+form);return new LlmProviders.HttpReply{Status=status,Body=content};};
            string rotated=LlmJson.Write(LlmJson.O("access_token","at-fixture-0002","refresh_token","rt-fixture-0002","expires_in",3600,"scope",LlmChatGpt.Scope));
            Expect(LlmChatGpt.AccessToken(profile,5000,()=>now,server(200,rotated))=="at-fixture-0001" && posts.Count==0,"Fresh ChatGPT token refreshed");
            var givenUp=new CancellationTokenSource();givenUp.Cancel();
            Expect(Throws(()=>LlmCall.Run(givenUp.Token,()=>LlmChatGpt.AccessToken(profile,5000,()=>now+3590,server(200,rotated))),false,LlmCall.CancelledText) &&
                   posts.Count==0,"A cancelled question still asked for a token refresh");
            Expect(LlmChatGpt.AccessToken(profile,5000,()=>now+3590,server(200,rotated))=="at-fixture-0002" && posts.Count==1 &&
                   posts[0].StartsWith(LlmChatGpt.TokenUrl+"?grant_type=refresh_token&client_id=oaiapp_new&refresh_token=rt-fixture-0001&resource=",StringComparison.Ordinal) &&
                   LlmChatGpt.Load(profile).Current.RefreshToken=="rt-fixture-0002","ChatGPT token refresh");
            Expect(LlmChatGpt.AccessToken(profile,5000,()=>now+7000,server(503,"{}"))=="at-fixture-0002","Temporary refresh failure dropped a valid token");
            // A refresh that fails only after the old token has run out of time does not hand that token out. "Out of time"
            // is the last 30 seconds before expiry (now+7190), the margin NeedsRefresh and the usability check share: the
            // first read is outside it, the read after the failed call is inside it.
            var ticks=new Queue<long>(new[]{now+7000,now+7170});
            Expect(Throws(()=>LlmChatGpt.AccessToken(profile,5000,()=>ticks.Count>1?ticks.Dequeue():ticks.Peek(),server(503,"{}")),false,"暫時無法使用"),"Expired token handed out after a slow refresh failure");
            Expect(Throws(()=>LlmChatGpt.AccessToken(profile,5000,()=>now+7180,server(400,"{\"error\":\"refresh_token_reused\"}")),true,"refresh_token_reused"),"Reused refresh token not fatal");
            var cleared=LlmChatGpt.Load(profile).Find("oaiapp_new");
            Expect(cleared!=null && !cleared.SignedIn && cleared.Subject=="user-1" &&
                   Throws(()=>LlmChatGpt.AccessToken(profile,5000,()=>now,server(200,rotated)),true,"尚未以ChatGPT登入"),"Unusable refresh token kept");
            var noPlan=new ChatGptState{HostId=state.HostId,Active="oaiapp_new"};noPlan.Accounts.Add(declined);LlmChatGpt.Save(profile,noPlan);
            Expect(Throws(()=>LlmChatGpt.AccessToken(profile,5000,()=>now,server(200,rotated)),true,"沒有授權"),"Plan use without the plan scope");
            // A refresh that narrows the grant keeps the rotated refresh token but hands out no token for the plan.
            LlmChatGpt.Save(profile,state);
            string narrowed=LlmJson.Write(LlmJson.O("access_token","at-fixture-0003","refresh_token","rt-fixture-0003","expires_in",3600,"scope","openid profile email offline_access resource.invoke"));
            Expect(Throws(()=>LlmChatGpt.AccessToken(profile,5000,()=>now+3590,server(200,narrowed)),true,"沒有授權") &&
                   LlmChatGpt.Load(profile).Current.RefreshToken=="rt-fixture-0003" && !LlmChatGpt.Load(profile).Current.Plan,"Refresh that dropped plan use");
            // An unknown error from the token endpoint shows only the HTTP status, never what the server sent back.
            LlmChatGpt.Save(profile,state);
            string echoed=null;
            try{LlmChatGpt.AccessToken(profile,5000,()=>now+3590,server(400,"{\"error\":\"rt-fixture-0001\"}"));}catch(LlmException e){echoed=e.Message;}
            Expect(echoed!=null && echoed.Contains("HTTP 400") && !echoed.Contains("fixture"),"Token endpoint error echoed to the player");
            // The store lock is a file in the profile, so a launcher in another Windows session is shut out while it is
            // held, and waits while another launcher holds it.
            Func<bool> sharedOpen=()=>{
                try{using(new FileStream(LlmChatGpt.LockPath(profile),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.ReadWrite)){}return true;}
                catch(IOException){return false;}
            };
            Expect(LlmChatGpt.Locked(profile,300,()=>!sharedOpen()) && sharedOpen(),"ChatGPT store lock does not shut out other launchers");
            using(new FileStream(LlmChatGpt.LockPath(profile),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
                Expect(Throws(()=>LlmChatGpt.Locked(profile,300,()=>0),false,"使用中"),"ChatGPT store lock ignored");
            Expect(LlmChatGpt.Locked(profile,300,()=>1)==1,"ChatGPT store lock not released");
            // Sign-out revokes the refresh token, and clears the tokens locally even when OpenAI cannot confirm.
            var revokes=new List<string>();
            LlmChatGpt.Save(profile,state);
            Expect(LlmChatGpt.SignOut(profile,"oaiapp_new",form=>{revokes.Add(form);return new LlmProviders.HttpReply{Status=200,Body=""};},ms=>{}) &&
                   revokes.Count==1 && revokes[0]=="token=rt-fixture-0001&token_type_hint=refresh_token&client_id=oaiapp_new" &&
                   !LlmChatGpt.Load(profile).Find("oaiapp_new").SignedIn,"Sign-out with revocation");
            LlmChatGpt.Save(profile,state);revokes.Clear();
            Expect(!LlmChatGpt.SignOut(profile,"oaiapp_new",form=>{revokes.Add(form);return new LlmProviders.HttpReply{Status=503,Body=""};},ms=>{}) &&
                   revokes.Count==3 && !LlmChatGpt.Load(profile).Find("oaiapp_new").SignedIn,"Sign-out without confirmed revocation");
        }
        // Inference: instructions plus one user item, streamed with store off, none of the fields this route rejects.
        var body=LlmJson.Parse(LlmChatGpt.Body("gpt-6.2-sol","RULES","SITUATION"));
        var input=((object[])body["input"])[0] as Dictionary<string,object>;
        Expect(Equals(body["instructions"],"RULES") && Equals(input["role"],"user") && Equals(input["content"],"SITUATION") && Equals(body["store"],false) &&
               Equals(body["stream"],true) && new[]{"max_output_tokens","temperature","top_p","metadata","truncation","user","previous_response_id",
               "background","prompt_cache_retention","safety_identifier"}.All(k=>!body.ContainsKey(k)),"ChatGPT request shape");
        Func<int,string,LlmProviders.HttpReply> reply=(status,content)=>new LlmProviders.HttpReply{Status=status,Body=content};
        Func<string,string> ev=json=>"event: x\ndata: "+json+"\n\n";
        string stream=ev("{\"type\":\"response.created\"}")+ev("{\"type\":\"response.output_text.delta\",\"delta\":\"{\\\"choice\\\"\"}")+
            ev("{\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"choice\\\": 4}\"}]}]}}");
        // The stream arrives in pieces and ends with its completed event: one more read fails, as a connection the server
        // keeps open would hang. The CRLF stream is cut between a CR and its LF.
        int half=stream.Length-12;
        string read=LlmChatGpt.ReadEvents(new SegmentReader(stream.Substring(0,half),stream.Substring(half)));
        Expect(LlmChatGpt.Reply(reply(200,read))=="{\"choice\": 4}","Event stream reply text lost");
        string crlfStream=stream.Replace("\n","\r\n");
        int cut=crlfStream.IndexOf('\r',crlfStream.IndexOf("output_text.delta",StringComparison.Ordinal))+1;
        string crlf=LlmChatGpt.ReadEvents(new SegmentReader(crlfStream.Substring(0,cut),crlfStream.Substring(cut)));
        Expect(LlmChatGpt.Reply(reply(200,crlf))=="{\"choice\": 4}","CRLF event stream misread");
        // A reply stops at the size limit, also inside a line that never ends.
        int over=LlmProviders.MaxReplyChars+1;
        Expect(Throws(()=>LlmChatGpt.ReadEvents(new StringReader("data: "+new string('x',over))),false,"上限") &&
               Throws(()=>LlmChatGpt.ReadEvents(new StringReader(new StringBuilder().Insert(0,": keep-alive\n",over/13+1).ToString())),false,"上限") &&
               Throws(()=>LlmProviders.ReadAll(new StringReader(new string('x',over))),false,"上限"),"Reply read past its size limit");
        Expect(Throws(()=>LlmChatGpt.Reply(reply(200,ev("{\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\",\"message\":\"limit\"}}}"))),true,LlmChatGpt.UsageUrl) &&
               Throws(()=>LlmChatGpt.Reply(reply(200,ev("{\"type\":\"response.output_text.delta\",\"delta\":\"x\"}"))),false,"中斷") &&
               Throws(()=>LlmChatGpt.Reply(reply(200,ev("{\"type\":\"error\",\"code\":\"subscription_sharing_user_unavailable\",\"message\":\"later\"}"))),false,null) &&
               Throws(()=>LlmChatGpt.Reply(reply(403,"{\"detail\":\"Unsupported country\"}")),true,"Unsupported country") &&
               Throws(()=>LlmChatGpt.Reply(reply(503,"{\"error\":{\"code\":\"subscription_sharing_usage_unavailable\",\"message\":\"later\"}}")),false,null) &&
               Throws(()=>LlmChatGpt.Reply(reply(400,"{\"error\":{\"code\":\"subscription_sharing_unsupported_capability\",\"param\":\"reasoning.effort\"}}")),true,"reasoning.effort"),"ChatGPT error classification");
        string leaked=LlmChatGpt.Scrub("bad eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJl and at-fixture-0002","at-fixture-0002");
        Expect(!leaked.Contains("eyJ") && !leaked.Contains("fixture") && leaked.Contains("[token]"),"Token echoed in an error message");
        // A token that the 160-character limit of an error's detail would cut in two: the detail is scrubbed before it is shortened.
        string cutToken="at-fixture-0123456789ABCDEFGHIJKLMNOP",cutJwt="eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.c2lnbmF0dXJl";
        Func<string,string> chatGptError=detail=>{try{LlmChatGpt.Reply(reply(403,"{\"detail\":\""+detail+"\"}"),cutToken);return "";}catch(LlmException e){return e.Message;}};
        string cutA=chatGptError(new string('x',150)+" "+cutToken),cutB=chatGptError(new string('x',150)+" "+cutJwt);
        Expect(cutA.Contains("[token]") && !cutA.Contains("at-fix") && cutB.Contains("[token]") && !cutB.Contains("eyJ"),"Part of a token left where a ChatGPT error detail was cut short");
        var models=LlmChatGpt.ModelList("{\"models\":[{\"slug\":\"gpt-6.2-sol\",\"display_name\":\"GPT-6.2 Sol\",\"visibility\":\"list\"},{\"slug\":\"hidden\",\"visibility\":\"hide\"},{\"slug\":\"gpt-6-luna\",\"visibility\":\"list\"}]}");
        Expect(models.Count==2 && models[0].Key=="gpt-6.2-sol" && models[0].Value=="GPT-6.2 Sol" && models[1].Value=="gpt-6-luna","ChatGPT model list");
        // Loopback callback: a taken port falls back; only /auth/callback with this attempt's state completes the wait.
        var taken=new TcpListener(IPAddress.Loopback,0);taken.Start();
        try{
            int busy=((IPEndPoint)taken.LocalEndpoint).Port;
            using(var callback=new ChatGptLoopback(busy)){
                Expect(callback.Port!=busy && callback.RedirectUri=="http://127.0.0.1:"+callback.Port+"/auth/callback","Callback port fallback");
                callback.Expect("s1");
                Func<string,string> get=path=>{
                    using(var tcp=new TcpClient()){
                        tcp.Connect(IPAddress.Loopback,callback.Port);
                        var s=tcp.GetStream();var bytes=Encoding.ASCII.GetBytes("GET "+path+" HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");s.Write(bytes,0,bytes.Length);
                        // The read has its own deadline; callback.Wait below cannot bound it.
                        s.ReadTimeout=5000;
                        try{return new StreamReader(s).ReadLine()??"";}catch(IOException){return "";}
                    }
                };
                Expect(get("/favicon.ico").Contains(" 404 ") && get("/auth/callback?code=c&state=wrong").Contains(" 400 ") &&
                       get("/auth/callback?code=c&state=s1").Contains(" 200 ") && callback.Wait(5000,CancellationToken.None)=="code=c&state=s1","Callback listener");
            }
        }finally{taken.Stop();}
        // The listener serves a few connections at a time, and closing it closes the ones still waiting for headers.
        var idle=new List<TcpClient>();
        try{
            Func<TcpClient,bool> shut=c=>{
                var s=c.GetStream();s.ReadTimeout=3000;
                try{return s.Read(new byte[1],0,1)==0;}
                catch(IOException e){var se=e.InnerException as SocketException;return se!=null && se.SocketErrorCode!=SocketError.TimedOut;}
            };
            var limited=new ChatGptLoopback(0);
            for(int i=0;i<=ChatGptLoopback.MaxConnections;i++){var c=new TcpClient();c.Connect(IPAddress.Loopback,limited.Port);idle.Add(c);}
            bool refused=shut(idle[ChatGptLoopback.MaxConnections]);
            // The connections within the limit are kept: the first is still served, the others stay open until the
            // listener closes, and closing it closes them.
            var first=idle[0].GetStream();first.ReadTimeout=3000;
            var request=Encoding.ASCII.GetBytes("GET /favicon.ico HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");first.Write(request,0,request.Length);
            string served;try{served=new StreamReader(first).ReadLine()??"";}catch(IOException){served="";}
            var waiting=idle.Skip(1).Take(ChatGptLoopback.MaxConnections-1).ToList();
            bool kept=waiting.All(c=>!c.Client.Poll(200000,SelectMode.SelectRead));
            limited.Dispose();
            Expect(refused && served.Contains(" 404 ") && kept && waiting.All(shut),"Callback listener connection limits");
        }finally{foreach(var c in idle)c.Close();}
        // Gateway: the ChatGPT route needs its profile and a sign-in; both problems turn the agent off.
        Expect(Throws(()=>LlmProviders.For(LlmChatGpt.Route,"gpt-6.2-sol",null),true,null) &&
               Throws(()=>LlmProviders.For(new LlmSettings(Path.Combine(dir,"chatgpt-none")){Route=LlmChatGpt.Route})("S","P",5000),true,"尚未以ChatGPT登入"),"ChatGPT route without a sign-in");
        Console.WriteLine("ChatGPT sign-in checks passed");
    }
    static void CheckUpdater(string dir,string package){
        string dest=Path.Combine(dir,"portable.exe"), staged=Path.Combine(dir,"staged.tmp");
        File.Copy(package,dest);File.Copy(package,staged);
        var release=new Published{Size=new FileInfo(package).Length,Digest=Game.HashFile(package),Version=ReleaseFeed.LauncherVersion(package)};
        ReleaseFeed.Verify(release,staged);
        using(var f=File.OpenWrite(staged)){f.WriteByte(0);}
        bool rejected=false;try{ReleaseFeed.Verify(release,staged);}catch(InvalidDataException){rejected=true;}
        Expect(rejected && Game.HashFile(dest)==release.Digest,"Corrupt package accepted");
        File.Copy(package,staged,true);
        // An older fixture with the same assembly identity and different bytes exercises rollback on a real replaced file.
        var helper=new Microsoft.CSharp.CSharpCodeProvider();
        var compiler=new System.CodeDom.Compiler.CompilerParameters {OutputAssembly=Path.Combine(dir,"YGO-LAN.exe"),GenerateExecutable=true};
        var result=helper.CompileAssemblyFromSource(compiler,"[assembly:System.Reflection.AssemblyVersion(\"1.0.0.0\")] class Entry {static void Main(){}}");
        if(result.Errors.HasErrors)throw new Exception("Cannot build rollback fixture");
        File.Copy(compiler.OutputAssembly,dest,true);string before=Game.HashFile(dest);
        bool rolledBack=false;
        try{Install.Replace(dest,new Version("1.0.0"),release,staged,delegate{throw new IOException("fixture apply failure");});}
        catch(IOException){rolledBack=true;}
        Expect(rolledBack && Game.HashFile(dest)==before,"Launcher rollback failed");
    }
}

sealed class SinkProbe : IAdvisorSink {
    public readonly List<AdvisorSnapshot> Snapshots=new List<AdvisorSnapshot>();
    public readonly List<string> Events=new List<string>();
    public void Snapshot(AdvisorSnapshot snapshot){lock(this)Snapshots.Add(snapshot);}
    // Called before an event is recorded, to stand in for a sink that is slow to take it.
    public Action<string> Hold;
    public void Event(int pid,string duel,string name){if(Hold!=null)Hold(name);lock(this)Events.Add(pid+"|"+duel+"|"+name);}
}

// Runs posted work at once, on the posting thread, so the hub checks need no message loop. Posted counts the pieces of
// work that have finished: a check can wait for one that comes from another thread (an answer that arrives late).
// Keeps posted work until Run, to order it after something else.
sealed class DeferredContext : SynchronizationContext {
    readonly List<Action> work=new List<Action>();
    public override void Post(SendOrPostCallback d,object state){lock(work)work.Add(()=>d(state));}
    public void Run(){Action[] all;lock(work){all=work.ToArray();work.Clear();}foreach(var a in all)a();}
}
sealed class InlineContext : SynchronizationContext {
    int posted;
    public int Posted{get{return Volatile.Read(ref posted);}}
    public override void Post(SendOrPostCallback work,object state){work(state);Interlocked.Increment(ref posted);}
}

// Hands out its pieces over successive reads and fails a read past the last one, so a reader that waits for the end of
// the stream is caught instead of hanging.
sealed class SegmentReader : TextReader {
    readonly string[] parts;int part,offset;
    public SegmentReader(params string[] pieces){parts=pieces;}
    public override int Read(char[] buffer,int index,int count){
        if(part>=parts.Length)throw new InvalidOperationException("The event stream was read past its last event.");
        int n=Math.Min(count,parts[part].Length-offset);
        parts[part].CopyTo(offset,buffer,index,n);
        offset+=n;if(offset==parts[part].Length){part++;offset=0;}
        return n;
    }
}
