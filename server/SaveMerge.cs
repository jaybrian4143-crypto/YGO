using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace YgoMaster
{
    internal static class SaveMerge
    {
        static readonly object Missing = new object();
        internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        internal static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(bytes));
        }

        internal static Map Parse(string text)
        {
            // Validate the whole document before handing it to the native, permissive loader.
            if(text.IndexOf("//",StringComparison.Ordinal)>=0 || Regex.IsMatch(text,@",\s*[}\]]"))
                text=Regex.Replace(text,@"""(?:\\.|[^""\\])*""|//[^\r\n]*|,\s*(?=[}\]])",
                    m=>m.Value[0]=='"'?m.Value:"");
            var reader = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            if (!(reader.DeserializeObject(text) is Map)) throw new InvalidDataException("JSON根節點必須是物件");
            var data = MiniJSON.Json.Deserialize(text) as Map;
            if (data == null) throw new InvalidDataException("無法解析JSON物件");
            return data;
        }

        static object At(Map map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : Missing;
        }
        static bool Integer(object value) { return value is int || value is long || value is uint || value is byte; }
        internal static bool Equal(object a, object b)
        {
            if (object.Equals(a, b)) return true;
            if (Integer(a) && Integer(b)) return Convert.ToInt64(a) == Convert.ToInt64(b);
            var x = a as Map; var y = b as Map;
            if (x != null && y != null)
                return x.Count == y.Count && x.All(e => Equal(e.Value, At(y,e.Key)));
            var l = a as List<object>; var r = b as List<object>;
            return l != null && r != null && l.Count == r.Count && !l.Where((v,i) => !Equal(v,r[i])).Any();
        }

        // baseline and live are native save snapshots, normalized to JSON types. Unknown disk keys survive.
        internal static Map Combine(Map baseline, Map live, Map disk, ISet<string> conflicts)
        {
            var result = new Map(disk);
            foreach (var item in live)
            {
                var key = item.Key;
                if (key == "Code" || key == "Token") { result[key] = item.Value; continue; }
                var onDisk = At(disk,key);
                if (onDisk == Missing && baseline.ContainsKey(key))
                    throw new InvalidDataException("缺少原有欄位 " + key);
                object final = Merge(At(baseline,key), item.Value, onDisk, key, key, conflicts);
                if (final == Missing) result.Remove(key); else result[key] = final;
            }
            return result;
        }

        internal static void FixCardTotals(Map data)
        {
            var cards=At(data,"Cards") as Map;
            if(cards!=null)foreach(var e in cards){
                var row=(Map)e.Value;
                row["tn"]=Styles.Sum(k=>row.ContainsKey(k)?Convert.ToInt64(row[k]):0L);
            }
        }

        static object Merge(object old, object live, object disk, string section, string key, ISet<string> conflicts)
        {
            if (Equal(disk, old) || Equal(disk, live)) return live;
            if (Equal(live, old)) return disk;
            var a = old as Map; var b = live as Map; var c = disk as Map;
            if ((a != null || old == Missing) && b != null && c != null)
            {
                var result = new Map();
                foreach (var k in b.Keys.Union(c.Keys))
                {
                    object v = Merge(At(a,k), At(b,k), At(c,k), section, k, conflicts);
                    if (v != Missing) result[k] = v;
                }
                if (section == "Cards" && result.ContainsKey("n"))
                    result["tn"] = Styles.Sum(f => result.ContainsKey(f) ? Convert.ToInt64(result[f]) : 0L);
                return result;
            }
            if (Integer(live) && Integer(disk) && (Integer(old) || old == Missing))
            {
                if (section == "Cards" && key == "st") return Math.Max(Convert.ToInt64(live), Convert.ToInt64(disk));
                if (section == "Cards" && key == "tn") return live; // recomputed from the six counts above
                bool card = section == "Cards" && Styles.Contains(key);
                if (card || section == "Gems" || section == "CraftPoints" || section == "OrbPoints" || section == "Exp")
                {
                    try
                    {
                        long n = checked(Convert.ToInt64(disk) + (Convert.ToInt64(live) - (old==Missing ? 0L : Convert.ToInt64(old))));
                        if (n >= 0 && n <= (card ? 255L : section == "Exp" ? long.MaxValue : int.MaxValue)) return n;
                    }
                    catch (OverflowException) { }
                }
            }
            // Same non-additive value changed on both sides. Keep game progress and tell the host.
            conflicts.Add(section);
            return live;
        }
        internal static readonly string[] Styles = { "n","p1n","p2n","p_n","p_p1n","p_p2n" };

        internal static void Validate(Map data, Map schema, Player player)
        {
            if (!data.ContainsKey("Code") || !Integer(data["Code"]) || Convert.ToInt64(data["Code"])!=player.Code ||
                !object.Equals(At(data,"Token"),At(schema,"Token")))
                throw new InvalidDataException("玩家編號或登入身分不符");
            foreach (var e in schema)
            {
                object v; if (!data.TryGetValue(e.Key,out v)) continue;
                bool bad = e.Value is Map ? !(v is Map) : e.Value is List<object> ? !(v is List<object>) :
                    Integer(e.Value) ? !Integer(v) : e.Value is string ? !(v is string) : false;
                if (bad) throw new InvalidDataException("欄位型別錯誤：" + e.Key);
                if (Integer(v) && e.Key!="Exp" && e.Key!="Code" && (Convert.ToInt64(v)<int.MinValue || Convert.ToInt64(v)>int.MaxValue))
                    throw new InvalidDataException("數值超出範圍：" + e.Key);
            }
            foreach (string k in new[]{"Gems","Exp","Level"})
                if(data.ContainsKey(k) && Convert.ToInt64(data[k])<0)throw new InvalidDataException(k+"不可為負數");
            foreach(string k in new[]{"CraftPoints","OrbPoints"}){
                var points=At(data,k) as Map;
                if(points!=null && points.Values.Any(v=>!Integer(v) || Convert.ToInt64(v)<0 || Convert.ToInt64(v)>int.MaxValue))
                    throw new InvalidDataException(k+"點數必須是非負整數");
            }
            foreach(string k in new[]{"WallpaperHome","TitleTags","Items"}){
                var ids=At(data,k) as List<object>;
                if(ids!=null && ids.Any(v=>!Integer(v) || Convert.ToInt64(v)<0 || Convert.ToInt64(v)>int.MaxValue))
                    throw new InvalidDataException(k+"包含無效的物品編號");
            }
            var cards = At(data,"Cards") as Map;
            if(cards!=null)foreach(var entry in cards)
            {
                int id; var row=entry.Value as Map;
                if(!int.TryParse(entry.Key,out id) || id<=0 || row==null || !Styles.Any(row.ContainsKey))
                    throw new InvalidDataException("Cards包含無效的卡片紀錄");
                foreach (string f in Styles)
                {
                    object v;if(row.TryGetValue(f,out v) && (!Integer(v) || Convert.ToInt64(v)<0 || Convert.ToInt64(v)>255))
                        throw new InvalidDataException("卡片加工數量須在0至255之間");
                }
            }
        }

        internal static void WriteCompared(string file, byte[] previous, string content)
        {
            string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp", undo=temp+".previous";
            var bytes=Utf8.GetBytes(content);
            try {
                using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    stream.Write(bytes,0,bytes.Length);stream.Flush(true);
                }
                if(previous==null){File.Move(temp,file);return;}
                if(!File.ReadAllBytes(file).SequenceEqual(previous))throw new IOException("存檔仍在寫入，請稍後再試");
                File.Replace(temp,file,undo);
                if(!File.ReadAllBytes(undo).SequenceEqual(previous)){
                    // A second writer won the gap before Replace. Keep its exact file.
                    if(File.ReadAllBytes(file).SequenceEqual(bytes))File.Replace(undo,file,null);
                    throw new IOException("存檔同時被修改，請核對後再試");
                }
                File.Delete(undo);
            } finally {if(File.Exists(temp)) File.Delete(temp);}
        }
    }
}
