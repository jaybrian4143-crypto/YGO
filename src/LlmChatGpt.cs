using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

// Sign in with ChatGPT for ChatGPT plan usage (developers.openai.com/siwc, the token-sharing-open-source pages, read
// 2026-12-07/08). The launcher is a public OAuth client: PKCE and a 127.0.0.1 loopback callback register this install as
// the player's own agent, and the access token calls the public Responses API on the player's ChatGPT plan. Tokens live
// in chatgpt.json beside llm.json, DPAPI-encrypted for this Windows user and owner-only; they never reach the game, the
// host, a URL or a log, and error text is scrubbed of them before it leaves the launcher.

sealed class ChatGptAccount {
    // One registration: the issued client id, the validated identity and its token set. No ID token is kept: the
    // launcher never sends id_token_hint, so a stored one would only be an idle secret.
    public string ClientId="",Subject="",Email="",AccessToken="",RefreshToken="";
    public long ExpiresAt,EarliestRefreshAt;
    public string[] Scopes=new string[0];
    public bool SignedIn{get{return RefreshToken.Length>0 || AccessToken.Length>0;}}
    public bool Plan{get{return Scopes.Contains(LlmChatGpt.PlanScope);}}
    public void Clear(){AccessToken=RefreshToken="";ExpiresAt=EarliestRefreshAt=0;Scopes=new string[0];}
}

sealed class ChatGptState {
    public string HostId="",Active="";
    public bool Welcomed;
    // The file was there but could not be decrypted or parsed: it reads as signed out, and the next save keeps it
    // under KeptName before writing over it (the player's decision, 2026-12-11).
    public bool Unreadable;
    public readonly List<ChatGptAccount> Accounts=new List<ChatGptAccount>();
    public ChatGptAccount Find(string clientId){return Accounts.FirstOrDefault(a=>a.ClientId==clientId);}
    public ChatGptAccount Current{get{return Find(Active);}}
}

// One authorization attempt; nothing in it outlives the attempt.
sealed class ChatGptPending {
    public string State,Nonce,Verifier,RedirectUri,ClientId,Subject,Email;
    public bool Register,Consent;
}

static class LlmChatGpt {
    public const string Route="chatgpt", Issuer="https://auth.openai.com", AuthorizeEndpoint=Issuer+"/api/accounts/authorize",
        TokenUrl=Issuer+"/api/accounts/oauth/token", RevokeUrl=Issuer+"/api/accounts/oauth/revoke", JwksUrl=Issuer+"/.well-known/jwks.json",
        Resource="https://api.openai.com/v1", ResponsesUrl=Resource+"/responses", ModelsUrl=Resource+"/models",
        Scope="openid profile email offline_access resource.invoke chatgpt.tokens.use.direct", PlanScope="chatgpt.tokens.use.direct",
        DynamicClient="dynamic_agent_client", AppName="YGO-LAN", UsageUrl="https://chatgpt.com/settings/usage";
    public const int PreferredPort=1455;
    // The guide's samples allow 5 seconds and ask for a small tolerance; a player's PC clock can be tens of seconds off,
    // and the ID token has just come from the token endpoint over TLS with its signature and nonce checked.
    public const int SkewSeconds=300;
    const string FormType="application/x-www-form-urlencoded";
    static readonly byte[] Entropy=Encoding.UTF8.GetBytes("YGO-LAN ChatGPT credentials v1");
    static readonly DateTime Epoch=new DateTime(1970,1,1,0,0,0,DateTimeKind.Utc);
    static readonly string[] Unusable={"invalid_grant","invalid_refresh_token","token_expired","refresh_token_expired","refresh_token_invalidated","refresh_token_reused"};
    static readonly Regex Jwt=new Regex(@"eyJ[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]{6,}\.[A-Za-z0-9_-]*");
    static readonly object Gate=new object();
    public static long Now(){return (long)(DateTime.UtcNow-Epoch).TotalSeconds;}

    // ---- Credential store ----
    public static string StorePath(string profile){return Path.Combine(profile,"chatgpt.json");}
    public static string LockPath(string profile){return Path.Combine(profile,"chatgpt.lock");}
    // Where a store that could not be read is kept when it is written over; only the latest one.
    public const string KeptName="chatgpt.json.unreadable";
    public static string KeptPath(string profile){return Path.Combine(profile,KeptName);}
    // Reads, refreshes and sign-ins run one at a time across threads and every launcher of this Windows user, each
    // re-reading the file inside the lock, so a rotating refresh token is never spent twice or overwritten by a stale
    // copy. The launcher runs once per Windows session, so any other launcher sharing this profile is in another
    // session, where a session-local mutex cannot reach it; a lock file in the profile, opened without sharing, can,
    // and Windows closes it if a launcher dies.
    public static T Locked<T>(string profile,int timeoutMs,Func<T> work){
        var clock=Stopwatch.StartNew();
        if(!Monitor.TryEnter(Gate,timeoutMs))throw Busy();
        try{using(Hold(profile,clock,timeoutMs))return work();}
        finally{Monitor.Exit(Gate);}
    }
    static FileStream Hold(string profile,Stopwatch clock,int timeoutMs){
        while(true){
            try{
                Directory.CreateDirectory(profile);
                return new FileStream(LockPath(profile),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            }catch(UnauthorizedAccessException){throw new LlmException("沒有權限使用這台電腦上的ChatGPT登入資料。",true);}
            catch(IOException e){
                // 32 is ERROR_SHARING_VIOLATION: another launcher holds the lock. Anything else is a real I/O failure.
                if((e.HResult&0xFFFF)!=32)throw new LlmException("暫時無法使用ChatGPT登入資料（"+e.GetType().Name+"），請稍後再試。",false);
                if(clock.ElapsedMilliseconds>=timeoutMs)throw Busy();
                Thread.Sleep(25);
            }
        }
    }
    static LlmException Busy(){return new LlmException("ChatGPT登入資料正在使用中，請稍後再試。",false);}
    public static ChatGptState Snapshot(string profile){return Locked(profile,5000,()=>Load(profile));}
    // A missing or undecryptable file means signed out. Any other read failure throws: treating it as empty and then
    // saving would erase the client registration and the rotating refresh token.
    public static ChatGptState Load(string profile){
        var state=new ChatGptState();string path=StorePath(profile);
        if(!File.Exists(path))return state;
        string text;
        try{text=File.ReadAllText(path,Encoding.UTF8);}
        catch(IOException e){throw new LlmException("暫時無法讀取ChatGPT登入資料（"+e.GetType().Name+"），請稍後再試。",false);}
        catch(UnauthorizedAccessException){throw new LlmException("沒有權限讀取這台電腦上的ChatGPT登入資料。",true);}  // no path: it holds the Windows user name and reaches the game log
        Dictionary<string,object> data;
        try{data=LlmJson.Parse(Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(LlmJson.Str(LlmJson.Parse(text),"protected")),Entropy,DataProtectionScope.CurrentUser)));}
        catch(CryptographicException){state.Unreadable=true;return state;}catch(FormatException){state.Unreadable=true;return state;}
        state.HostId=LlmJson.Str(data,"host_id");state.Active=LlmJson.Str(data,"active");state.Welcomed=Equals(LlmJson.Get(data,"welcomed"),true);
        foreach(var a in LlmJson.Items(data,"accounts")){
            var account=new ChatGptAccount{ClientId=LlmJson.Str(a,"client_id"),Subject=LlmJson.Str(a,"subject"),Email=LlmJson.Str(a,"email"),
                AccessToken=LlmJson.Str(a,"access_token"),RefreshToken=LlmJson.Str(a,"refresh_token"),ExpiresAt=Seconds(LlmJson.Get(a,"expires_at")),
                EarliestRefreshAt=Seconds(LlmJson.Get(a,"earliest_refresh_at")),Scopes=Words(LlmJson.Str(a,"scope"))};
            if(account.ClientId.Length>0)state.Accounts.Add(account);
        }
        return state;
    }
    public static void Save(string profile,ChatGptState state){
        Directory.CreateDirectory(profile);
        string path=StorePath(profile),temp=path+".tmp";
        var data=LlmJson.O("host_id",state.HostId,"active",state.Active,"welcomed",state.Welcomed,"accounts",state.Accounts.Select(a=>LlmJson.O(
            "client_id",a.ClientId,"subject",a.Subject,"email",a.Email,"access_token",a.AccessToken,"refresh_token",a.RefreshToken,
            "expires_at",a.ExpiresAt,"earliest_refresh_at",a.EarliestRefreshAt,"scope",string.Join(" ",a.Scopes))).ToArray());
        byte[] blob=ProtectedData.Protect(Encoding.UTF8.GetBytes(LlmJson.Write(data)),Entropy,DataProtectionScope.CurrentUser);
        File.WriteAllText(temp,LlmJson.Write(LlmJson.O("version",1,"protected",Convert.ToBase64String(blob))),new UTF8Encoding(false));
        // Owner-only, as the SIWC storage guidance asks (0600 on Unix).
        var acl=new FileSecurity();acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User,FileSystemRights.FullControl,AccessControlType.Allow));
        File.SetAccessControl(temp,acl);
        if(state.Unreadable && File.Exists(path)){
            string kept=KeptPath(profile);
            if(File.Exists(kept))File.Delete(kept);
            File.Move(path,kept);
        }
        if(File.Exists(path))File.Replace(temp,path,null);else File.Move(temp,path);
        File.SetAccessControl(path,acl);
        state.Unreadable=false;
    }
    public static string NewHostId(){return "urn:uuid:"+Guid.NewGuid().ToString("D");}
    // One stable ext_agent_host_id per install, chosen before its first sign-in.
    public static string HostId(string profile){
        return Locked(profile,30000,()=>{var s=Load(profile);if(s.HostId.Length==0){s.HostId=NewHostId();Save(profile,s);}return s.HostId;});
    }
    // The SIWC UI guidelines show the "You're using your ChatGPT plan" notice once, on the first sign-in with plan use.
    public static bool FirstPlanUse(string profile){
        return Locked(profile,30000,()=>{var s=Load(profile);if(s.Welcomed)return false;s.Welcomed=true;Save(profile,s);return true;});
    }
    // Makes an account the one in use and returns the one that was. Checked under the lock: an account that is gone or
    // signed out by then is refused, so the settings dialog never saves the route with an account that cannot answer.
    // usable false puts back what an earlier call returned, whatever its state, and only while the account in use is
    // still onlyFrom: a choice saved meanwhile by another launcher of this user stands.
    public static string SetActive(string profile,string clientId,bool usable=true,string onlyFrom=null){
        return Locked(profile,30000,()=>{
            var s=Load(profile);string before=s.Active;
            if(onlyFrom!=null && before!=onlyFrom)return before;
            if(usable){
                var a=s.Find(clientId);
                if(a==null || !a.SignedIn)throw new LlmException("所選的ChatGPT帳號已經登出或不存在，請重新選擇。",false);
            }
            if(s.Active!=clientId){s.Active=clientId;Save(profile,s);}
            return before;
        });
    }

    // ---- Authorization request and callback ----
    public static string Base64Url(byte[] b){return Convert.ToBase64String(b).TrimEnd('=').Replace('+','-').Replace('/','_');}
    public static byte[] FromBase64Url(string s){
        s=s.Replace('-','+').Replace('_','/');
        switch(s.Length%4){case 1:throw new FormatException();case 2:s+="==";break;case 3:s+="=";break;}
        return Convert.FromBase64String(s);
    }
    static string RandomValue(){var b=new byte[32];using(var rng=RandomNumberGenerator.Create())rng.GetBytes(b);return Base64Url(b);}
    public static string Challenge(string verifier){using(var sha=SHA256.Create())return Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));}
    public static bool Same(string a,string b){
        if(a==null || b==null || a.Length!=b.Length)return false;
        int d=0;for(int i=0;i<a.Length;i++)d|=a[i]^b[i];return d==0;
    }
    // A fresh state, nonce and PKCE verifier per attempt. account null registers a new client for a new ChatGPT account.
    public static ChatGptPending Begin(ChatGptAccount account,string redirectUri,bool consent){
        return new ChatGptPending{State=RandomValue(),Nonce=RandomValue(),Verifier=RandomValue(),RedirectUri=redirectUri,Consent=consent,Register=account==null,
            ClientId=account==null?DynamicClient:account.ClientId,Subject=account==null?"":account.Subject,Email=account==null?"":account.Email};
    }
    public static string Authorization(ChatGptPending p,string hostId){
        var q=new List<string>{"response_type","code","client_id",p.ClientId,"redirect_uri",p.RedirectUri,"scope",Scope,"resource",Resource,
            "state",p.State,"nonce",p.Nonce,"code_challenge",Challenge(p.Verifier),"code_challenge_method","S256","ext_agent_host_id",hostId};
        // agent_name_hint only on first registration; a returning account gets its saved email as login_hint. No
        // id_token_hint, so no ID token ever lands in the browser's address bar or history.
        if(p.Register)q.AddRange(new[]{"agent_name_hint",AppName});
        else if(p.Email.Length>0)q.AddRange(new[]{"login_hint",p.Email});
        // Re-enabling plan use after a decline asks for consent again; ordinary sign-ins never force it.
        if(p.Consent)q.AddRange(new[]{"prompt","consent"});
        return AuthorizeEndpoint+"?"+Form(q.ToArray());
    }
    public static string Form(params string[] pairs){
        var parts=new List<string>();
        for(int i=0;i+1<pairs.Length;i+=2)parts.Add(pairs[i]+"="+Uri.EscapeDataString(pairs[i+1]));
        return string.Join("&",parts);
    }
    public static Dictionary<string,string> Query(string query){
        var d=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var part in (query??"").Split('&')){
            if(part.Length==0)continue;
            int eq=part.IndexOf('=');
            string key=Unescape(eq<0?part:part.Substring(0,eq)),value=eq<0?"":Unescape(part.Substring(eq+1));
            if(d.ContainsKey(key))throw Fail("登入回應含有重複的參數，已拒絕。");
            d[key]=value;
        }
        return d;
    }
    static string Unescape(string s){return Uri.UnescapeDataString(s.Replace('+',' '));}
    // Validates this attempt's callback and returns the code and the client id to exchange it with.
    public static string Code(string query,ChatGptPending p,out string clientId){
        var q=Query(query);string value;
        if(!q.TryGetValue("state",out value) || !Same(value,p.State))throw Fail("登入回應與這次登入不符，已拒絕。");
        if(q.TryGetValue("error",out value)){
            if(value=="access_denied")throw Fail("已在瀏覽器拒絕授權，沒有登入。");
            throw Fail("ChatGPT登入失敗（"+Clip(value,60)+"）。");
        }
        string code;
        if(!q.TryGetValue("code",out code) || code.Length==0)throw Fail("登入回應缺少授權碼。");
        string issued;q.TryGetValue("client_id",out issued);issued=issued??"";
        if(p.Register){
            // A new registration's callback carries the issued client id; without one the registration is incomplete.
            if(issued==DynamicClient || !Regex.IsMatch(issued,@"^[A-Za-z0-9._:-]{1,200}$"))throw Fail("ChatGPT沒有核發用戶端代號，註冊未完成，請再試一次。");
            clientId=issued;
        }else{
            if(issued.Length>0 && issued!=p.ClientId)throw Fail("登入回應屬於另一個用戶端註冊，已拒絕。");
            clientId=p.ClientId;
        }
        return code;
    }
    public static string Exchange(ChatGptPending p,string clientId,string code){
        return Form("grant_type","authorization_code","client_id",clientId,"code",code,"code_verifier",p.Verifier,"redirect_uri",p.RedirectUri,"resource",Resource);
    }
    static LlmException Fail(string message){return new LlmException(message,true);}
    static string Clip(string s,int n){return s.Length>n?s.Substring(0,n)+"…":s;}

    // ---- Tokens ----
    // Turns the code-exchange reply into a validated account: ID token signature and claims, the same account on a
    // re-sign-in, a refresh token, and the granted scopes (only chatgpt.tokens.use.direct enables plan use).
    public static ChatGptAccount Complete(ChatGptPending p,string clientId,LlmProviders.HttpReply reply,string jwks,long now){
        var data=LlmJson.Parse(reply.Body);
        if(reply.Status!=200){
            string code=ErrorCode(data);
            if(code=="invalid_grant")throw Fail("授權碼已失效，請重新登入。");
            throw Fail("ChatGPT登入失敗（HTTP "+reply.Status+Shown(code)+"）。");
        }
        var claims=ValidateIdToken(LlmJson.Str(data,"id_token"),jwks,clientId,p.Nonce,now);
        string subject=LlmJson.Str(claims,"sub");
        if(!p.Register && p.Subject.Length>0 && subject!=p.Subject)throw Fail("登入的ChatGPT帳號與所選帳號不同，已拒絕。請選擇該帳號或新增帳號。");
        var account=new ChatGptAccount{ClientId=clientId,Subject=subject,Email=LlmJson.Str(claims,"email")};
        if(account.Email.Length==0)account.Email=p.Email;
        Apply(account,data,now);
        if(account.AccessToken.Length==0 || account.RefreshToken.Length==0)throw Fail("ChatGPT沒有回傳完整的登入權杖，請再試一次。");
        return account;
    }
    // A token reply replaces the access token, expiry, scopes and rotating refresh token together.
    static void Apply(ChatGptAccount a,Dictionary<string,object> data,long now){
        a.AccessToken=LlmJson.Str(data,"access_token");
        string refresh=LlmJson.Str(data,"refresh_token");if(refresh.Length>0)a.RefreshToken=refresh;
        long life=Seconds(LlmJson.Get(data,"expires_in"));a.ExpiresAt=now+(life>0?life:3600);
        a.EarliestRefreshAt=Seconds(LlmJson.Get(data,"earliest_refresh_at"));
        string scope=LlmJson.Str(data,"scope");if(scope.Length>0)a.Scopes=Words(scope);
    }
    static string[] Words(string s){return s.Split(' ').Where(w=>w.Length>0).Distinct().ToArray();}
    static string ErrorCode(Dictionary<string,object> d){
        var e=LlmJson.Get(d,"error");
        return e is string?(string)e:LlmJson.Str(e as Dictionary<string,object>,"code");
    }
    // A token endpoint error code reaches the player only if it is a standard OAuth code (RFC 6749 section 5.2):
    // anything else could carry a token echoed back, so only the HTTP status is shown.
    static readonly string[] OAuthCodes={"invalid_request","invalid_client","invalid_grant","unauthorized_client","unsupported_grant_type",
        "invalid_scope","access_denied","server_error","temporarily_unavailable"};
    static string Shown(string code){return OAuthCodes.Contains(code)?"，"+code:"";}
    // earliest_refresh_at has no documented type: a number is Unix seconds (milliseconds if implausibly large), a string
    // is read as a number or an ISO 8601 time, anything else is ignored. Also used for expires_in and JWT times.
    public static long Seconds(object v){
        var s=v as string;double n;
        if(s!=null){
            if(!double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out n)){
                DateTime t;
                if(!DateTime.TryParse(s,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out t))return 0;
                n=(t-Epoch).TotalSeconds;
            }
        }else if(v is int || v is long || v is decimal || v is double)n=Convert.ToDouble(v);
        else return 0;
        if(n>1e11)n/=1000;
        return n>0 && n<1e11?(long)n:0;
    }
    // OpenID Connect ID token check as in the SIWC website guide: RS256 only, one key from OpenAI's JWKS chosen by kid
    // (RSA, 2048 bits or more), then issuer, audience and azp, expiry, issue time, nonce, subject and session id.
    public static Dictionary<string,object> ValidateIdToken(string token,string jwks,string clientId,string nonce,long now){
        var parts=(token??"").Split('.');
        if(parts.Length!=3 || token.Length>65536)throw Fail("ChatGPT回傳的ID token格式不正確。");
        Dictionary<string,object> header,claims;byte[] signature;
        try{
            header=LlmJson.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[0])));
            claims=LlmJson.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[1])));
            signature=FromBase64Url(parts[2]);
        }catch(FormatException){throw Fail("ChatGPT回傳的ID token格式不正確。");}
        string kid=LlmJson.Str(header,"kid");
        if(LlmJson.Str(header,"alg")!="RS256" || kid.Length==0)throw Fail("ID token的簽章演算法不符，已拒絕。");
        var keys=LlmJson.Items(LlmJson.Parse(jwks),"keys").Where(k=>LlmJson.Str(k,"kid")==kid).ToList();
        if(keys.Count!=1)throw Fail("找不到ID token的簽章金鑰，已拒絕。");
        var key=keys[0];var ops=LlmJson.Get(key,"key_ops") as IEnumerable;
        if(LlmJson.Str(key,"kty")!="RSA" || (LlmJson.Get(key,"alg")!=null && LlmJson.Str(key,"alg")!="RS256") ||
           (LlmJson.Get(key,"use")!=null && LlmJson.Str(key,"use")!="sig") || (ops!=null && !ops.OfType<string>().Contains("verify")))
            throw Fail("ID token的簽章金鑰不符，已拒絕。");
        try{
            byte[] modulus=FromBase64Url(LlmJson.Str(key,"n")).SkipWhile(b=>b==0).ToArray(),exponent=FromBase64Url(LlmJson.Str(key,"e"));
            if(Bits(modulus)<2048 || exponent.Length==0)throw Fail("ID token的簽章金鑰太短，已拒絕。");
            using(var rsa=new RSACng()){
                rsa.ImportParameters(new RSAParameters{Modulus=modulus,Exponent=exponent});
                if(!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0]+"."+parts[1]),signature,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1))
                    throw Fail("ID token的簽章無效，已拒絕。");
            }
        }catch(FormatException){throw Fail("ID token的簽章金鑰格式不正確。");}
        catch(CryptographicException){throw Fail("ID token的簽章無法驗證，已拒絕。");}
        var aud=LlmJson.Get(claims,"aud");
        var audiences=aud is string?new[]{(string)aud}:aud is IEnumerable?((IEnumerable)aud).OfType<string>().ToArray():new string[0];
        object azp=LlmJson.Get(claims,"azp"),sid=LlmJson.Get(claims,"sid");
        long exp=Seconds(LlmJson.Get(claims,"exp")),iat=Seconds(LlmJson.Get(claims,"iat"));
        if(LlmJson.Str(claims,"iss")!=Issuer || !audiences.Contains(clientId) || ((audiences.Length>1 || azp!=null) && !Equals(azp,clientId)) ||
           exp==0 || now>exp+SkewSeconds || iat==0 || iat>now+SkewSeconds || !Same(LlmJson.Get(claims,"nonce") as string,nonce) ||
           LlmJson.Str(claims,"sub").Trim().Length==0 || (sid!=null && (!(sid is string) || ((string)sid).Trim().Length==0)))
            throw Fail("ID token的內容不符（簽發者、對象、有效期限或nonce），已拒絕。");
        return claims;
    }
    static int Bits(byte[] n){if(n.Length==0)return 0;int bits=(n.Length-1)*8,top=n[0];while(top>0){bits++;top>>=1;}return bits;}

    // Refresh within five minutes of expiry but not before earliest_refresh_at, and always in the last 30 seconds.
    public static bool NeedsRefresh(ChatGptAccount a,long now){
        if(a.AccessToken.Length==0 || now>=a.ExpiresAt-30)return true;
        return now>=a.ExpiresAt-300 && now>=a.EarliestRefreshAt;
    }
    // A question that is cancelled (LlmCall) does not end the refresh call: cut off after the server has rotated the
    // refresh token, it would lose the new one and sign the player out. Ask stops once the token is back.
    // clientId: the account to answer with; null for the one in use. The settings dialog names the account it shows,
    // which becomes the one in use only when the dialog is saved (the player's decision, 2026-12-11).
    public static string AccessToken(string profile,int timeoutMs,string clientId=null){
        var clock=Stopwatch.StartNew();
        return AccessToken(profile,timeoutMs,Now,(url,form)=>LlmCall.Run(CancellationToken.None,
            ()=>LlmProviders.Send("POST",url,null,FormType,"application/json",form,Math.Max(1000,timeoutMs-(int)clock.ElapsedMilliseconds))),clientId);
    }
    public static string AccessToken(string profile,int timeoutMs,Func<long> clock,Func<string,string,LlmProviders.HttpReply> post,string clientId=null){
        return Locked(profile,timeoutMs,()=>{
            long now=clock();
            var state=Load(profile);var a=clientId==null?state.Current:state.Find(clientId);
            if(a==null || !a.SignedIn)throw new LlmException("尚未以ChatGPT登入。請在「LLM建議設定」按「Continue with ChatGPT」。",true);
            if(!a.Plan)throw NoPlan();
            if(!NeedsRefresh(a,now))return a.AccessToken;
            // Asked again after the refresh call: a slow failure can outlast the old token.
            Func<bool> usable=()=>a.AccessToken.Length>0 && clock()<a.ExpiresAt-30;
            if(a.RefreshToken.Length==0){
                if(usable())return a.AccessToken;
                a.Clear();Save(profile,state);
                throw new LlmException("ChatGPT登入已過期。請在「LLM建議設定」重新登入。",true);
            }
            // A question cancelled while it waited for the lock asks for no refresh; one already sent runs to its end.
            if(LlmCall.Cancelled)throw LlmCall.Stopped();
            LlmProviders.HttpReply reply;
            try{reply=post(TokenUrl,Form("grant_type","refresh_token","client_id",a.ClientId,"refresh_token",a.RefreshToken,"resource",Resource));}
            catch(LlmException e){if(usable())return a.AccessToken;throw Scrub(e,a.AccessToken,a.RefreshToken);}
            var data=LlmJson.Parse(reply.Body);
            if(reply.Status==200 && LlmJson.Str(data,"access_token").Length>0){
                // Save first so the rotated refresh token is kept; a refresh can also narrow the grant, and without the
                // plan scope this request must not go out.
                Apply(a,data,now);Save(profile,state);
                if(!a.Plan)throw NoPlan();
                return a.AccessToken;
            }
            string code=ErrorCode(data);
            if(Unusable.Contains(code)){
                a.Clear();Save(profile,state);
                throw new LlmException("ChatGPT登入已失效（"+code+"）。請在「LLM建議設定」重新登入。",true);
            }
            if(code=="invalid_client")throw new LlmException("ChatGPT不接受這個應用程式註冊（invalid_client）。請在「LLM建議設定」新增ChatGPT帳號重新登入。",true);
            if(reply.Status==429 || reply.Status>=500){
                if(usable())return a.AccessToken;
                throw new LlmException("ChatGPT登入服務暫時無法使用（HTTP "+reply.Status+"），請稍後再試。",false);
            }
            throw new LlmException("無法更新ChatGPT登入（HTTP "+reply.Status+Shown(code)+"）。請在「LLM建議設定」重新登入。",true);
        });
    }
    static LlmException NoPlan(){return new LlmException("這個ChatGPT登入沒有授權使用ChatGPT方案。請在「LLM建議設定」重新登入並允許使用方案。",true);}

    // ---- Sign-in and sign-out ----
    // One attempt in the system browser. clientId null registers a new client for a new ChatGPT account; otherwise
    // the attempt re-authorizes that registration and must come back as the same account. Only a validated result is
    // saved and made active.
    // activate: make the signed-in account the one in use. The settings dialog passes false and does that on save.
    public static ChatGptAccount SignIn(string profile,string clientId,bool consent,CancellationToken cancel,bool activate=true){
        string host=HostId(profile);
        ChatGptAccount known=clientId==null?null:Locked(profile,30000,()=>Load(profile).Find(clientId));
        if(clientId!=null && known==null)throw Fail("找不到所選的ChatGPT帳號。");
        using(var callback=new ChatGptLoopback(PreferredPort)){
            var pending=Begin(known,callback.RedirectUri,consent);
            callback.Expect(pending.State);
            try{using(Process.Start(new ProcessStartInfo(Authorization(pending,host)){UseShellExecute=true})){}}
            catch(Win32Exception){throw Fail("無法開啟瀏覽器。");}
            string issued;
            string code=Code(callback.Wait(600000,cancel),pending,out issued);
            // A cancel that lost the race with the browser's callback still ends the attempt here, before a token is
            // asked for. From the exchange on the attempt runs to its end: the server may already have issued tokens,
            // and dropping them could leave the account's stored sign-in dead.
            cancel.ThrowIfCancellationRequested();
            var tokens=LlmProviders.Send("POST",TokenUrl,null,FormType,"application/json",Exchange(pending,issued,code),30000);
            var jwks=LlmProviders.Send("GET",JwksUrl,null,null,"application/json",null,30000);
            if(jwks.Status!=200)throw Fail("無法取得OpenAI的簽章金鑰（HTTP "+jwks.Status+"）。");
            var account=Complete(pending,issued,tokens,jwks.Body,Now());
            return Locked(profile,30000,()=>{
                var state=Load(profile);
                state.Accounts.RemoveAll(a=>a.ClientId==account.ClientId);state.Accounts.Add(account);
                if(activate)state.Active=account.ClientId;
                Save(profile,state);
                return account;
            });
        }
    }
    // Revokes the refresh token at OpenAI (an empty 200 is success, also for an already-invalid token), retries network
    // failures and 5xx briefly, then clears the token set locally either way. The registration and host id stay.
    public static bool SignOut(string profile,string clientId){
        return SignOut(profile,clientId,form=>LlmProviders.Send("POST",RevokeUrl,null,FormType,"application/json",form,10000),Thread.Sleep);
    }
    public static bool SignOut(string profile,string clientId,Func<string,LlmProviders.HttpReply> post,Action<int> wait){
        return Locked(profile,60000,()=>{
            var state=Load(profile);var a=state.Find(clientId);
            if(a==null || !a.SignedIn)return true;
            bool confirmed=a.RefreshToken.Length==0;
            for(int attempt=0;attempt<3 && !confirmed;attempt++){
                if(attempt>0)wait(attempt*1500);
                try{
                    var r=post(Form("token",a.RefreshToken,"token_type_hint","refresh_token","client_id",a.ClientId));
                    if(r.Status==200)confirmed=true;else if(r.Status<500)break;
                }catch(LlmException){}
            }
            a.Clear();Save(profile,state);
            return confirmed;
        });
    }

    // ---- Inference ----
    // Responses API on the player's plan: rules as instructions, the question as the only input item, store off and
    // streaming on (both required on this route), and none of the fields the preview rejects. The thinking level is
    // reasoning.effort, the player's choice of medium, high or xhigh as on the API key route (the player's decision,
    // 2026-12-11). The route's documentation lists no effort values (read 2026-12-11) and no level has been sent to
    // it for real; a level it turns down comes back as subscription_sharing_unsupported_capability, which Problem
    // answers with advice to lower the level. service_tier is not sent: the route does not document the field.
    public static string Body(string model,string system,string prompt,string effort=LlmRoutes.DefaultApiEffort){
        return LlmJson.Write(LlmJson.O("model",model,"instructions",system,"input",new object[]{LlmJson.O("role","user","content",prompt)},
            "reasoning",LlmJson.O("effort",LlmRoutes.ApiEffort(effort)),"store",false,"stream",true));
    }
    public static string Ask(string profile,string model,string system,string prompt,int timeoutMs,string clientId=null,string effort=LlmRoutes.DefaultApiEffort){
        var clock=Stopwatch.StartNew();
        string token=AccessToken(profile,timeoutMs,clientId);
        if(LlmCall.Cancelled)throw LlmCall.Stopped();
        int left=timeoutMs-(int)clock.ElapsedMilliseconds;
        if(left<500)throw new LlmException("等待模型回覆逾時。",false);
        try{return Reply(LlmProviders.Send("POST",ResponsesUrl,Bearer(token),"application/json","text/event-stream",Body(model,system,prompt,effort),left,ReadEvents,true),token);}
        catch(LlmException e){throw Scrub(e,token);}
    }
    static Dictionary<string,string> Bearer(string token){return new Dictionary<string,string>{{"Authorization","Bearer "+token}};}
    // Collects the event stream line by line up to the end of its first terminal event, so an answer never waits for
    // the server to close the connection. Lines end at CR, LF or CRLF; the stream, a line that never ends included,
    // stops at the reply size limit.
    // The answer's text is reported as its deltas arrive (LiveText), for the advice window to show meanwhile.
    public static string ReadEvents(TextReader reader){
        var text=new StringBuilder();var data=new StringBuilder();var line=new StringBuilder();var live=new LiveText();
        int[] eventAt={0};var pieces=new StringBuilder();
        var buffer=new char[8192];bool cr=false;int n;
        while((n=reader.Read(buffer,0,buffer.Length))>0){
            for(int i=0;i<n;i++){
                char c=buffer[i];
                if(c=='\n' && cr){cr=false;continue;}
                cr=c=='\r';
                if(c!='\r' && c!='\n'){line.Append(c);continue;}
                if(EventLine(line.ToString(),text,data,live,eventAt,pieces))return text.ToString();
                line.Clear();
            }
            if(text.Length+line.Length>LlmProviders.MaxReplyChars)throw LlmProviders.TooLong();
        }
        if(line.Length>0 && EventLine(line.ToString(),text,data,live,eventAt,pieces))return text.ToString();
        // A last event whose closing empty line never came is still that event.
        if(EventLine("",text,data,live,eventAt,pieces))return text.ToString();
        // No event stream at all (an HTTP error's JSON body, or a whole response object): as it came.
        string whole=text.ToString();
        if(whole.TrimStart().StartsWith("{",StringComparison.Ordinal))return whole;
        // The stream ended without its last event: the text that came is handed on for the reply parser to refuse.
        text.Length=eventAt[0];
        if(pieces.Length>0)text.Append("data: ").Append(LlmJson.Write(LlmJson.O("type","response.output_text.delta","delta",pieces.ToString()))).Append("\n\n");
        return text.ToString();
    }
    // Takes one line of the stream; true once a terminal event has ended.
    // Of the events before the last one only the text is kept, in pieces: what is returned is one text delta event
    // holding all of it, then the event that ended the stream. The size limit then counts the answer and not the
    // wrapping of every event, which is many times the text in a long stream. An event that cannot be read, or a text
    // delta without text, ends the stream as broken: the answer would be short of that piece.
    // eventAt[0]: where the event being read starts in text.
    static bool EventLine(string line,StringBuilder text,StringBuilder data,LiveText live,int[] eventAt,StringBuilder pieces){
        text.Append(line).Append('\n');
        if(line.StartsWith("data:",StringComparison.Ordinal)){data.Append(line.Substring(5).TrimStart(' ')).Append('\n');return false;}
        if(line.Length>0)return false;
        if(data.Length==0){eventAt[0]=text.Length;return false;}
        string json=data.ToString();data.Clear();
        if(json.Trim()=="[DONE]"){text.Length=eventAt[0];return false;}
        var ev=LlmJson.Parse(json);string type=LlmJson.Str(ev,"type");
        object piece=LlmJson.Get(ev,"delta");
        bool broken=ev.Count==0 || type.Length==0 || (type=="response.output_text.delta" && !(piece is string));
        if(Terminal(type) || broken){
            string last=broken?"data: "+LlmJson.Write(LlmJson.O("type","error","error",LlmJson.O("code",LlmProviders.StreamBroken,"message","")))+"\n\n":text.ToString(eventAt[0],text.Length-eventAt[0]);
            text.Length=eventAt[0];
            if(pieces.Length>0)text.Append("data: ").Append(LlmJson.Write(LlmJson.O("type","response.output_text.delta","delta",pieces.ToString()))).Append("\n\n");
            text.Append(last);
            return true;
        }
        text.Length=eventAt[0];
        if(type=="response.output_text.delta"){
            if(pieces.Length+((string)piece).Length>LlmProviders.MaxReplyChars)throw LlmProviders.TooLong();
            pieces.Append((string)piece);live.Add((string)piece);
        }
        return false;
    }
    // The events of a collected stream, in order.
    public static IEnumerable<Dictionary<string,object>> Events(string body){
        var data=new StringBuilder();
        foreach(var raw in ((body??"")+"\n\n").Split('\n')){
            string line=raw.TrimEnd('\r');
            if(line.StartsWith("data:",StringComparison.Ordinal)){data.Append(line.Substring(5).TrimStart(' ')).Append('\n');continue;}
            if(line.Length>0 || data.Length==0)continue;
            var ev=LlmJson.Parse(data.ToString());data.Clear();
            yield return ev;
        }
    }
    static bool Terminal(string type){return type=="response.completed" || type=="response.failed" || type=="response.incomplete" || type=="error";}
    // Success only on response.completed; usage limits can arrive as response.failed after the stream has begun.
    // token (here, in Error and in Classify): the request's access token, cut out of an error's text before it is shortened.
    public static string Reply(LlmProviders.HttpReply r,string token=null){
        if(r.Status!=200)throw Error(r.Status,r.Body,token);
        var deltas=new StringBuilder();var data=new StringBuilder();
        foreach(var raw in (r.Body+"\n\n").Split('\n')){
            string line=raw.TrimEnd('\r');
            if(line.StartsWith("data:",StringComparison.Ordinal)){data.Append(line.Substring(5).TrimStart(' ')).Append('\n');continue;}
            if(line.Length>0 || data.Length==0)continue;
            var ev=LlmJson.Parse(data.ToString());data.Clear();
            var response=LlmJson.Obj(ev,"response");
            switch(LlmJson.Str(ev,"type")){
                case "response.output_text.delta":deltas.Append(LlmJson.Str(ev,"delta"));break;
                case "response.completed":{
                    LlmProviders.ReportOpenAIUsage(response);
                    string text=LlmProviders.OutputText(response);
                    if(text.Length==0)text=deltas.ToString();
                    if(text.Length==0){
                        // The model declined in place of an answer: a refusal part, with its own words.
                        string declined=LlmProviders.RefusalPart(response);
                        // Scrubbed whole, before DeclinedText cuts it: a token cut in two would pass the scrub in Ask.
                        if(declined!=null)throw new LlmException(LlmProviders.DeclinedText("ChatGPT",Scrub(declined,token))+LlmProviders.Rephrase,false);
                        throw new LlmException("ChatGPT沒有回覆文字。",false);
                    }
                    return text;
                }
                case "response.failed":{
                    var e=LlmJson.Obj(response,"error");
                    throw Classify(0,LlmJson.Str(e,"code"),LlmJson.Str(e,"param"),LlmJson.Str(e,"message"),token);
                }
                case "response.incomplete":{
                    string reason=LlmJson.Str(LlmJson.Obj(response,"incomplete_details"),"reason");
                    if(reason=="content_filter")throw new LlmException(LlmProviders.RefusalText("ChatGPT",reason)+LlmProviders.Rephrase,false);
                    throw new LlmException("ChatGPT的回覆未完成（"+reason+"）。",false);
                }
                case "error":{
                    var e=LlmJson.Get(ev,"error") is Dictionary<string,object>?LlmJson.Obj(ev,"error"):ev;
                    if(LlmJson.Str(e,"code")==LlmProviders.StreamBroken)throw new LlmException("ChatGPT的回覆在完成前中斷。",false);
                    throw Classify(0,LlmJson.Str(e,"code"),LlmJson.Str(e,"param"),LlmJson.Str(e,"message"),token);
                }
            }
        }
        throw new LlmException("ChatGPT的回覆在完成前中斷。",false);
    }
    // Before a stream opens the body may be a Responses error object or a bare {"detail": "..."} from direct admission.
    public static LlmException Error(int status,string body,string token=null){
        var data=LlmJson.Parse(body);var e=LlmJson.Obj(data,"error");
        string detail=LlmJson.Str(e,"message");
        if(detail.Length==0)detail=LlmJson.Get(data,"detail") as string??"";
        return Classify(status,LlmJson.Str(e,"code"),LlmJson.Str(e,"param"),detail,token);
    }
    // The SIWC "Errors and recovery" table. Fatal marks what stays the same on every later question (limits,
    // eligibility, permissions, invalid requests); availability problems and rate limits fail only this question.
    // The texts are scrubbed whole, before any of them is shortened: of a token cut short, the rest would stay.
    public static LlmException Classify(int status,string code,string param,string detail,string token=null){
        code=Scrub(code,token);param=Scrub(param,token);detail=Scrub(detail,token);
        string d=detail.Length==0?"":"："+Clip(detail,160);
        switch(code){
            case "subscription_sharing_usage_limit_exceeded":
                return new LlmException("已達ChatGPT方案的用量上限（可能是方案本身或YGO-LAN的上限），LLM建議暫時無法使用。請到 "+UsageUrl+" 查看。",true);
            case "subscription_sharing_user_not_eligible":return new LlmException("這個ChatGPT帳號、工作區或政策目前不能在此使用ChatGPT方案"+d,true);
            case "subscription_sharing_unsupported_capability":
                return new LlmException("ChatGPT方案不支援這個請求的設定（"+(param.Length>0?param:"未指明")+"），可能是所選模型不支援"+
                    (param.StartsWith("reasoning")?"；請在「LLM建議設定」調低思考程度":"")+d,true);
            case "subscription_sharing_route_not_supported":return new LlmException("ChatGPT方案不支援這個API路徑"+d,true);
            case "subscription_sharing_invalid_user":return new LlmException("ChatGPT無法驗證這個登入，請在「LLM建議設定」重新登入"+d,true);
            case "chatpass_v2_scope_not_authorized":case "chatpass_v2_invalid_authorization_context":
                return new LlmException("這個ChatGPT登入的授權不足以使用ChatGPT方案，請在「LLM建議設定」重新登入並允許"+d,true);
            case "subscription_sharing_usage_unavailable":case "subscription_sharing_user_unavailable":
                return new LlmException("ChatGPT方案的用量或帳號資訊暫時無法確認，請稍後再試"+d,false);
        }
        // A policy check turned this question down. Read before the status: it can come as HTTP 403, which would
        // otherwise be reported as a problem with the sign-in.
        if(LlmProviders.OpenAIPolicyCode(code))return new LlmException(LlmProviders.RefusalText("ChatGPT",code)+LlmProviders.Rephrase,false);
        if(status==401)return new LlmException("ChatGPT不接受這個登入（HTTP 401），請在「LLM建議設定」確認帳號或重新登入"+d,true);
        if(status==403)return new LlmException("ChatGPT拒絕這個請求（HTTP 403），可能是地區或權限限制"+d,true);
        if(status==404)return new LlmException("ChatGPT找不到指定的模型（HTTP 404）"+d,true);
        if(status==400)return new LlmException("ChatGPT不接受這個請求（HTTP 400）"+d,true);
        if(status==429)return new LlmException("ChatGPT已達速率上限（HTTP 429）"+d,false);
        if(status==0)return new LlmException("ChatGPT的回覆失敗"+(code.Length>0?"（"+Clip(code,60)+"）":"")+d,false);
        return new LlmException("ChatGPT暫時無法使用（HTTP "+status+"）"+d,false);
    }
    public static List<KeyValuePair<string,string>> Models(string profile,int timeoutMs,string clientId=null){
        var clock=Stopwatch.StartNew();
        string token=AccessToken(profile,timeoutMs,clientId);
        int left=timeoutMs-(int)clock.ElapsedMilliseconds;
        if(left<500)throw new LlmException("等待模型回覆逾時。",false);
        try{
            var r=LlmProviders.Send("GET",ModelsUrl,Bearer(token),null,"application/json",null,left);
            if(r.Status!=200)throw Error(r.Status,r.Body,token);
            return ModelList(r.Body);
        }catch(LlmException e){throw Scrub(e,token);}
    }
    // The account's catalog in server order: models meant for display (visibility "list"), as slug and display name.
    public static List<KeyValuePair<string,string>> ModelList(string body){
        return LlmJson.Items(LlmJson.Parse(body),"models").Where(m=>LlmJson.Str(m,"visibility")=="list" && LlmProviders.ValidModel(LlmJson.Str(m,"slug")))
            .Select(m=>new KeyValuePair<string,string>(LlmJson.Str(m,"slug"),LlmJson.Str(m,"display_name").Length>0?LlmJson.Str(m,"display_name"):LlmJson.Str(m,"slug"))).ToList();
    }
    // Error text goes to the game and its log: the tokens in use and anything shaped like a JWT are cut out first.
    public static string Scrub(string text,params string[] secrets){
        foreach(var s in secrets)if(!string.IsNullOrEmpty(s) && s.Length>=8)text=text.Replace(s,"[token]");
        return Jwt.Replace(text,"[token]");
    }
    static LlmException Scrub(LlmException e,params string[] secrets){
        string clean=Scrub(e.Message,secrets);
        return clean==e.Message?e:new LlmException(clean,e.Fatal,e.Refused);
    }
}

// The OAuth redirect target http://127.0.0.1:<port>/auth/callback: loopback only and bound exclusively, so no other
// program shares the port. Only a request carrying this attempt's state completes the wait; anything else gets an
// error page and the wait goes on.
sealed class ChatGptLoopback : IDisposable {
    public const string CallbackPath="/auth/callback";
    // A browser opens a few connections at most. A connection that has not sent its headers within the deadline gives
    // up its slot, and closing the listener closes every connection still open.
    public const int MaxConnections=8,HeaderMs=10000;
    readonly TcpListener listener;
    readonly TaskCompletionSource<string> result=new TaskCompletionSource<string>();
    readonly HashSet<TcpClient> open=new HashSet<TcpClient>();
    volatile string expected;
    volatile bool closed;
    public readonly int Port;
    public string RedirectUri{get{return "http://127.0.0.1:"+Port+CallbackPath;}}
    public ChatGptLoopback(int preferred){
        listener=Open(preferred)??Open(0);
        if(listener==null)throw new LlmException("無法在這台電腦開啟登入回呼的連接埠。",true);
        Port=((IPEndPoint)listener.LocalEndpoint).Port;
        Task.Run(()=>AcceptLoop());
    }
    static TcpListener Open(int port){
        var l=new TcpListener(IPAddress.Loopback,port){ExclusiveAddressUse=true};
        try{l.Start();return l;}catch(SocketException){l.Stop();return null;}
    }
    public void Expect(string state){expected=state;}
    async Task AcceptLoop(){
        while(true){
            TcpClient client;
            try{client=await listener.AcceptTcpClientAsync().ConfigureAwait(false);}
            catch(Exception){
                if(!closed)result.TrySetException(new LlmException("登入回呼的連接埠意外關閉，請再試一次。",true));
                return;
            }
            if(!Admit(client)){client.Close();continue;}
            var connection=client;
            var ignored=Task.Run(()=>Serve(connection));
        }
    }
    bool Admit(TcpClient client){
        lock(open){
            if(closed || open.Count>=MaxConnections)return false;
            open.Add(client);return true;
        }
    }
    void Serve(TcpClient client){
        try{
            var stream=client.GetStream();stream.WriteTimeout=5000;
            string target=Target(stream,Stopwatch.StartNew());if(target==null)return;
            int q=target.IndexOf('?');
            if((q<0?target:target.Substring(0,q))!=CallbackPath){Page(stream,404,"Not Found","找不到這個頁面。");return;}
            string query=q<0?"":target.Substring(q+1),state=expected,value;
            Dictionary<string,string> fields=null;
            try{fields=LlmChatGpt.Query(query);}catch(LlmException){}
            if(state==null || fields==null || !fields.TryGetValue("state",out value) || !LlmChatGpt.Same(value,state)){
                Page(stream,400,"Bad Request","這不是目前這次登入的回應。");return;
            }
            // The callback counts once its state matches: a browser that leaves before the page arrives does not undo
            // it. The page goes first so the listener is still open while it is written.
            try{Page(stream,200,"OK","已收到ChatGPT的登入結果，可以關閉這個分頁並回到YGO-LAN。");}catch(IOException){}catch(ObjectDisposedException){}
            result.TrySetResult(query);
        }catch(IOException){}catch(ObjectDisposedException){}catch(SocketException){}catch(InvalidOperationException){}
        finally{
            lock(open)open.Remove(client);
            client.Close();
        }
    }
    // The request target of a GET request line, once the headers have arrived within the header deadline.
    static string Target(NetworkStream s,Stopwatch clock){
        var buffer=new byte[16384];int total=0;
        while(total<buffer.Length){
            int left=HeaderMs-(int)clock.ElapsedMilliseconds;if(left<=0)return null;
            s.ReadTimeout=left;
            int n=s.Read(buffer,total,buffer.Length-total);if(n<=0)return null;
            total+=n;
            string head=Encoding.ASCII.GetString(buffer,0,total);
            if(head.IndexOf("\r\n\r\n",StringComparison.Ordinal)<0)continue;
            var parts=head.Substring(0,head.IndexOf("\r\n",StringComparison.Ordinal)).Split(' ');
            return parts.Length==3 && parts[0]=="GET" && parts[2].StartsWith("HTTP/1.",StringComparison.Ordinal)?parts[1]:null;
        }
        return null;
    }
    static void Page(Stream s,int status,string reason,string text){
        var body=Encoding.UTF8.GetBytes("<!doctype html><html lang=\"zh-Hant\"><head><meta charset=\"utf-8\"><title>YGO-LAN</title></head>"+
            "<body style=\"font:16px sans-serif;margin:3em\"><p>"+WebUtility.HtmlEncode(text)+"</p></body></html>");
        var head=Encoding.ASCII.GetBytes("HTTP/1.1 "+status+" "+reason+"\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: "+body.Length+
            "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        s.Write(head,0,head.Length);s.Write(body,0,body.Length);s.Flush();
    }
    // The query string of the callback. Cancelling throws OperationCanceledException.
    public string Wait(int timeoutMs,CancellationToken cancel){
        try{
            if(!result.Task.Wait(timeoutMs,cancel))throw new LlmException("等待瀏覽器登入逾時，請再試一次。",true);
        }catch(AggregateException e){
            var inner=e.InnerException as LlmException;
            if(inner==null)throw;
            throw inner;
        }
        return result.Task.Result;
    }
    public void Dispose(){
        closed=true;listener.Stop();
        TcpClient[] pending;
        lock(open){pending=open.ToArray();open.Clear();}
        foreach(var c in pending)c.Close();
    }
}
