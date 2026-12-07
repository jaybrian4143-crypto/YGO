using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace YgoMaster
{
    internal sealed class RefreshState
    {
        internal string Baseline, FileHash;
        internal bool Overlay;
        internal bool DeckRetry;
        internal bool InDuel;
        internal long Revision, Delivered;
        internal readonly HashSet<string> Conflicts = new HashSet<string>();
        internal Map Extra = new Map();
        internal Dictionary<string, string> DeckHashes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, int> DeckIds = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        internal readonly object DeckLock = new object();
    }

    partial class Player
    {
        internal readonly RefreshState Refresh = new RefreshState();
        internal void ApplyPersisted(Player p)
        {
            // Session, authenticated identity, active duel, room and network client stay on this object.
            Name=p.Name; Rank=p.Rank; Rate=p.Rate; Level=p.Level; Exp=p.Exp; Gems=p.Gems;
            IconId=p.IconId; IconFrameId=p.IconFrameId; AvatarId=p.AvatarId; Wallpaper=p.Wallpaper;
            WallpaperHome=p.WallpaperHome; DuelBgmMode=p.DuelBgmMode; Items=p.Items; TitleTags=p.TitleTags;
            CardFavorites=p.CardFavorites; CardLock=p.CardLock; Cards.AdoptContents(p.Cards); ShopState=p.ShopState;
            SoloLastPlayedChaterId=p.SoloLastPlayedChaterId; SoloChapters=p.SoloChapters;
            CraftPoints=p.CraftPoints; OrbPoints=p.OrbPoints; CardFiles=p.CardFiles;
            Decks=p.Decks; NextDeckUId=p.NextDeckUId;
            Duel.SelectedDeck.Clear();foreach(var e in p.Duel.SelectedDeck)Duel.SelectedDeck[e.Key]=e.Value;
            lock(Friends){Friends.Clear();foreach(var e in p.Friends)Friends[e.Key]=e.Value;}
        }
    }
    partial class GameServer
    {
        // Ordinary requests can still run concurrently (in particular both sides of matchmaking).
        readonly ReaderWriterLockSlim refreshGate = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion);
        internal void WithLiveState(Action work)
        {
            refreshGate.EnterReadLock();try{work();}finally{refreshGate.ExitReadLock();}
        }

        static string PublicSnapshot(Map data)
        {
            var copy=new Map(data);copy.Remove("Token");copy.Remove("Code");
            return MiniJSON.Json.Serialize(copy);
        }
        static Map Normalized(Map data) { return (Map)MiniJSON.Json.Deserialize(MiniJSON.Json.Serialize(data)); }
        static string Decode(byte[] bytes){return SaveMerge.Utf8.GetString(bytes).TrimStart('\uFEFF');}
        void RememberLoaded(Player player,byte[] raw,Map data)
        {
            if(!MultiplayerEnabled)return;
            var state=player.Refresh;
            state.FileHash=raw==null?null:SaveMerge.Hash(raw);
            Map live=CapturePlayer(player);
            state.Baseline=PublicSnapshot(data??live);
            if(data!=null)state.Extra=data.Where(e=>!live.ContainsKey(e.Key)).ToDictionary(e=>e.Key,e=>e.Value);
        }

        static Map Merged(Player player,Map live,Map disk,ISet<string> conflicts)
        {
            Map schema=Normalized(live);
            SaveMerge.Validate(disk,schema,player);
            Map baseline=player.Refresh.Baseline==null?schema:(Map)MiniJSON.Json.Deserialize(player.Refresh.Baseline);
            var merged=SaveMerge.Combine(baseline,schema,disk,conflicts);
            SaveMerge.Validate(merged,schema,player);
            SaveMerge.FixCardTotals(merged);
            return merged;
        }
        void PersistPlayer(Player player,Map live)
        {
            string dir=GetPlayerDirectory(player);Directory.CreateDirectory(dir);
            string file=Path.Combine(dir,"Player.json");var state=player.Refresh;
            byte[] previous=File.Exists(file)?File.ReadAllBytes(file):null;
            if(previous==null && state.FileHash!=null)throw new IOException("原有存檔已移走");
            string hash=previous==null?null:SaveMerge.Hash(previous);
            bool edited=MultiplayerEnabled && previous!=null && (state.Overlay || state.FileHash!=hash);
            Map output=new Map(live);
            if(edited)
                output=Merged(player,live,SaveMerge.Parse(Decode(previous)),state.Conflicts);
            else foreach(var e in state.Extra)if(!output.ContainsKey(e.Key))output.Add(e.Key,e.Value);
            string formatted=MiniJSON.Json.Format(MiniJSON.Json.Serialize(output));
            SaveMerge.WriteCompared(file,previous,formatted);
            if(MultiplayerEnabled){
                state.FileHash=SaveMerge.Hash(SaveMerge.Utf8.GetBytes(formatted));
                state.Baseline=PublicSnapshot(live);
                state.Extra=output.Where(e=>!live.ContainsKey(e.Key)).ToDictionary(e=>e.Key,e=>e.Value);
                // The client's changes are on disk. Explicit refresh imports external differences into memory.
                state.Overlay=edited;
            }
            player.RequiresSaving=false;
        }

        static string DeckHash(string file){return SaveMerge.Hash(File.ReadAllBytes(file));}
        static bool IsDeckFile(string file){
            return file.EndsWith(".json",StringComparison.OrdinalIgnoreCase) || file.EndsWith(".ydk",StringComparison.OrdinalIgnoreCase);
        }
        void RememberDeck(Player player,string file,int id)
        {
            if(!MultiplayerEnabled || !File.Exists(file))return;
            string name=Path.GetFileName(file);
            player.Refresh.DeckHashes[name]=DeckHash(file);player.Refresh.DeckIds[name]=id;
        }
        void ForgetDeck(Player player,string file)
        {
            if(!MultiplayerEnabled || string.IsNullOrEmpty(file))return;
            string name=Path.GetFileName(file);player.Refresh.DeckHashes.Remove(name);player.Refresh.DeckIds.Remove(name);
        }
        byte[] ExpectedDeck(Player player,string file)
        {
            if(!string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)),Path.GetFullPath(GetDecksDirectory(player)),StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("牌組檔案位置不符");
            string expected;bool tracked=player.Refresh.DeckHashes.TryGetValue(Path.GetFileName(file),out expected);
            byte[] bytes=null;
            if(File.Exists(file)){NoLink(file);bytes=File.ReadAllBytes(file);}
            if(tracked!=(bytes!=null) || (tracked && SaveMerge.Hash(bytes)!=expected))
                throw new IOException("牌組檔已在主機上變更");
            return bytes;
        }
        void SaveDeckFile(Player player,DeckInfo deck)
        {
            if(!MultiplayerEnabled){deck.Save();return;}
            if(string.IsNullOrEmpty(deck.File) || deck.IsRandomDeckPath)return;
            Directory.CreateDirectory(GetDecksDirectory(player));
            byte[] prior=ExpectedDeck(player,deck.File);
            string encoded=deck.IsYdkDeck?YdkHelper.SerializeDeck(deck):MiniJSON.Json.Serialize(deck.ToDictionaryEx());
            SaveMerge.WriteCompared(deck.File,prior,encoded);
            string name=Path.GetFileName(deck.File);
            player.Refresh.DeckHashes[name]=SaveMerge.Hash(SaveMerge.Utf8.GetBytes(encoded));
            player.Refresh.DeckIds[name]=deck.Id;
        }
        void DeleteDeckFile(Player player,DeckInfo deck)
        {
            if(!MultiplayerEnabled){if(File.Exists(deck.File))File.Delete(deck.File);return;}
            if(string.IsNullOrEmpty(deck.File) || deck.IsRandomDeckPath)return;
            var prior=ExpectedDeck(player,deck.File);
            if(prior!=null){
                var parked=deck.File+"."+Guid.NewGuid().ToString("N")+".previous";
                File.Move(deck.File,parked);
                if(!File.ReadAllBytes(parked).SequenceEqual(prior)){
                    if(!File.Exists(deck.File))File.Move(parked,deck.File);
                    throw new IOException("牌組檔同時被修改");
                }
                File.Delete(parked);
            }
            ForgetDeck(player,deck.File);
        }
        static void NoLink(string file)
        {
            if((File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("存檔目錄內含連接點");
        }
        Dictionary<string,string> DeckFiles(Player p)
        {
            var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            string dir=GetDecksDirectory(p);
            if(Directory.Exists(dir)){
                NoLink(dir);
                foreach(string file in Directory.GetFiles(dir).Where(IsDeckFile)){
                    NoLink(file);result.Add(Path.GetFileName(file),DeckHash(file));
                }
            }
            return result;
        }
        static bool SameDecks(Dictionary<string,string> a, Dictionary<string,string> b){
            return a.Count==b.Count && a.All(e=>b.ContainsKey(e.Key) && b[e.Key]==e.Value);
        }
        void GuardDeckWrite(Player p)
        {
            if(MultiplayerEnabled && !SameDecks(p.Refresh.DeckHashes,DeckFiles(p)))
                throw new InvalidDataException("牌組檔已在主機上變更，請先重新整理主機。");
        }
        void RunPlayerAct(GameServerWebRequest request,Action dispatch)
        {
            if(!MultiplayerEnabled){dispatch();return;}
            if(!request.ActName.StartsWith("Deck.",StringComparison.Ordinal)){
                dispatch();
                if(request.ErrorCode==0 && request.ResultCode==0){
                    if(request.ActName=="Duel.begin")request.Player.Refresh.InDuel=true;
                    if(request.ActName=="Duel.end" || request.ActName=="User.home" || request.ActName=="User.entry")request.Player.Refresh.InDuel=false;
                }
                return;
            }
            lock(request.Player.Refresh.DeckLock){
                switch(request.ActName){
                    case "Deck.update_deck": case "Deck.update_deck_reg": case "Deck.delete_deck":
                    case "Deck.delete_deck_multi": case "Deck.set_deck_accessory": case "Deck.set_accessory":
                    case "Deck.copy_structure_multi":
                        try{GuardDeckWrite(request.Player);}
                        catch(InvalidDataException){request.ResultCode=(int)ResultCodes.DeckCode.ERROR_DECK_CONFIG;return;}
                        catch(IOException){request.ResultCode=(int)ResultCodes.DeckCode.ERROR_DECK_CONFIG;return;}
                        break;
                }
                try{dispatch();}
                catch(InvalidDataException){request.Player.Refresh.DeckRetry=true;request.ResultCode=(int)ResultCodes.DeckCode.ERROR_DECK_CONFIG;}
                catch(IOException){request.Player.Refresh.DeckRetry=true;request.ResultCode=(int)ResultCodes.DeckCode.ERROR_DECK_CONFIG;}
                catch(UnauthorizedAccessException){request.Player.Refresh.DeckRetry=true;request.ResultCode=(int)ResultCodes.DeckCode.ERROR_DECK_CONFIG;}
            }
        }
        void StageDecks(Player live,Player next,Dictionary<string,string> files)
        {
            var s=live.Refresh;next.NextDeckUId=live.NextDeckUId;
            foreach(var entry in files.OrderBy(x=>x.Key,StringComparer.OrdinalIgnoreCase)){
                string file=Path.Combine(GetDecksDirectory(live),entry.Key);
                int id;bool known=s.DeckIds.TryGetValue(entry.Key,out id);
                if(!known){do{id=next.NextDeckUId++;}while(id==DeckInfo.TradeDeckId);}
                var deck=new DeckInfo{File=file,Id=id};
                if(file.EndsWith(".json",StringComparison.OrdinalIgnoreCase)){
                    var contents=SaveMerge.Parse(File.ReadAllText(file));
                    if(!contents.ContainsKey("m") && string.IsNullOrWhiteSpace(Utils.GetValue<string>(contents,"random_deck_path")))throw new InvalidDataException("牌組缺少主牌組 m");
                    foreach(var pile in new[]{"m","e","s","t"}){
                        object part;if(!contents.TryGetValue(pile,out part))continue;
                        var map=part as Map;
                        if(map==null)throw new InvalidDataException("牌組卡片清單格式錯誤");
                        object list,rare;map.TryGetValue("ids",out list);map.TryGetValue("r",out rare);
                        var ids=list as List<object>;var rarities=rare as List<object>;
                        if((map.Count>0 && ids==null) || (rare!=null && (rarities==null || ids==null || rarities.Count!=ids.Count ||
                           rarities.Any(v=>!(v is long) || (long)v<0 || (long)v>3))) ||
                           (ids!=null && ids.Any(v=>!(v is long) || (long)v<=0 || (long)v>int.MaxValue)))
                            throw new InvalidDataException("牌組卡片編號與加工清單無效");
                    }
                    if(contents.ContainsKey("random_deck_path") && !string.IsNullOrEmpty(contents["random_deck_path"] as string)
                       && (!known || !live.Decks.ContainsKey(id) || !string.Equals(live.Decks[id].File,contents["random_deck_path"] as string,StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("隨機牌組來源路徑已變更");
                    deck.FromDictionaryEx(contents);
                }
                else {
                    string[] lines=File.ReadAllLines(file);
                    if(!lines.Any(l=>!string.IsNullOrWhiteSpace(l)) || lines.Select(l=>l.Trim()).Any(l=>{
                        long value;return l.Length>0 && !l.StartsWith("#") && !l.StartsWith("!") && (!long.TryParse(l,out value) || value<=0);
                    }))throw new InvalidDataException("YDK牌組包含無效的卡片編號或內容");
                    deck.Name=Path.GetFileNameWithoutExtension(file)+".ydk";
                    YdkHelper.LoadDeck(deck,string.Join("\n",lines));
                }
                if(deck.RegulationId==0)deck.RegulationId=DeckInfo.DefaultRegulationId;
                deck.FixupRegulation();deck.Id=id;next.Decks.Add(id,deck);next.Refresh.DeckIds[entry.Key]=id;
            }
        }
        bool RefreshOne(Player p)
        {
            var s=p.Refresh;string dir=GetPlayerDirectory(p),file=Path.Combine(dir,"Player.json");
            NoLink(dir);NoLink(file);
            byte[] raw=File.ReadAllBytes(file);string hash=SaveMerge.Hash(raw);
            var decks=DeckFiles(p);
            if(!s.Overlay && !s.DeckRetry && hash==s.FileHash && SameDecks(s.DeckHashes,decks))return false;
            var table=p.DuelRoom==null?null:p.DuelRoom.GetTable(p);
            if(p.ActiveTrade!=null || s.InDuel || (table!=null && !table.IsDuelComplete &&
               (table.State==DuelRoomTableState.Matched || table.State==DuelRoomTableState.Dueling)))
                throw new InvalidDataException("對戰或交換進行中，結束後可重試");

            var conflicts=new HashSet<string>();var live=CapturePlayer(p);var disk=SaveMerge.Parse(Decode(raw));
            var merged=Merged(p,live,disk,conflicts);
            var next=new Player(p.Code);StageDecks(p,next,decks);
            LoadPlayerData(next,merged,false);
            if(!SameDecks(decks,DeckFiles(p)))throw new IOException("讀取期間牌組有變更");
            // Persist live progress that was not yet in the edited file, before publishing the staged state.
            if(!SaveMerge.Equal(merged,disk)){
                string formatted=MiniJSON.Json.Format(MiniJSON.Json.Serialize(merged));
                SaveMerge.WriteCompared(file,raw,formatted);hash=SaveMerge.Hash(SaveMerge.Utf8.GetBytes(formatted));
            }else if(DeckHash(file)!=hash)throw new IOException("讀取期間玩家存檔有變更");
            p.ApplyPersisted(next);
            s.DeckIds=next.Refresh.DeckIds;s.DeckHashes=decks;s.Overlay=false;s.DeckRetry=false;s.FileHash=hash;
            s.Baseline=PublicSnapshot(merged);
            s.Extra=merged.Where(e=>!live.ContainsKey(e.Key)).ToDictionary(e=>e.Key,e=>e.Value);
            foreach(var k in conflicts)s.Conflicts.Add(k);
            s.Revision++;return true;
        }
        internal string RefreshPlayers()
        {
            if(!MultiplayerEnabled)return "ERR 目前的主機尚未啟用多人模式。";
            // Do not queue a blocking writer: a matching request may be waiting for a second reader.
            var wait=Stopwatch.StartNew();
            while(!refreshGate.TryEnterWriteLock(0)){
                if(wait.ElapsedMilliseconds>=2500)return "ERR 主機正在處理遊戲操作，請稍後重試。";
                Thread.Sleep(25);
            }
            try{
                Player[] players;lock(playersLock){players=playersById.Values.ToArray();}
                int updated=0;var notices=new List<string>();int failed=0;
                foreach(var p in players)try{
                    if(RefreshOne(p))updated++;
                    if(p.Refresh.Conflicts.Count>0){
                        notices.Add(p.Code+" 同時修改，採遊戲值："+string.Join("、",p.Refresh.Conflicts));
                        p.Refresh.Conflicts.Clear();
                    }
                }catch(Exception e){
                    failed++;
                    string reason=e is InvalidDataException && e.Message.Length<80?e.Message:"請檢查JSON、數值及檔案是否仍在寫入";
                    notices.Add(p.Code+" 未套用："+reason);
                }
                string message="已重新整理 "+updated+" 位玩家，檢查 "+players.Length+" 位。";
                if(failed>0)message+="另有 "+failed+" 位未套用。";
                if(updated>0)message+="回到主畫面開啟商店，再進入牌組即可讀取新資料。";
                if(notices.Count>0)message+=" "+string.Join("；",notices.Take(4));
                return (failed==0?"OK ":"ERR ")+message;
            }finally{refreshGate.ExitWriteLock();}
        }
        long AttachRefreshedState(GameServerWebRequest request)
        {
            var p=request.Player;var s=p.Refresh;
            if(s.Revision<=Interlocked.Read(ref s.Delivered))return 0;
            switch(request.ActName){
                case "User.entry": case "User.home": case "Shop.get_list": case "Deck.get_deck_list":
                case "Solo.info": case "EventNotify.get_list": break;
                default:return 0;
            }
            request.Remove("Cards.have","Cards.favorite","Cards.lock","Item.have","Deck.list","DeckList");
            if(request.ActName!="Shop.get_list")request.Remove("Shop");
            if(request.ActName!="Solo.info")request.Remove("Solo");
            WriteCards(request);WriteItem(request);WriteUser(request);WriteDeck(request);
            foreach(int id in p.Decks.Keys)WriteDeckList(request,id);
            WriteCardFileHave(request);
            return s.Revision;
        }
    }
}
