// LLM duel core, shared by the game client and a headless engine harness kept outside this repository: visibility-filtered
// board, deck list, duel timeline and the text the advice window injects into every question (client/LlmAdvisor.cs
// in the game, src/LlmAdvisor.cs in the launcher). It has no game, network or JSON dependencies, so the harness
// compiles this same file against duel.dll and checks the text for leaks.
//
// What the injected text contains:
// - the seat's own hand, extra deck, field, graveyard and banished cards;
// - public cards: face-up field cards, both graveyards, face-up banished cards, revealed hand cards;
// - pile counts, LP, turn and phase;
// - the seat's own deck list as card counts sorted by card id (never the deck order);
// - a timeline built from changes between two filtered boards and from engine announcements about cards this
//   seat sees (activations, chain links, summons).
// The opponent's hand, deck, extra deck and face-down cards never contribute a card id or name,
// and unique ids never appear in the text.
// IAgentReader has getters only. The game client implements nothing that answers a decision: the paused agent
// that did is compiled into the harness only and is not in this repository either.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace YgoMasterClient
{
    /// <summary>Engine getters for one seat's view of the board. In the game they go through the upstream proxy
    /// functions (the host's snapshot in a PvP duel, duel.dll itself otherwise); the harness calls duel.dll.</summary>
    interface IAgentReader
    {
        int GetLP(int player);
        int GetTurnNum();
        int WhichTurnNow();
        int GetCurrentPhase();
        int GetCardNum(int player, int pos);
        int GetCardUniqueID(int player, int pos, int index);
        int GetCardIDByUniqueID(int uniqueId);
        int GetCardFace(int player, int pos, int index);
        int GetCardTurn(int player, int pos, int index);
        bool GetHandCardOpen(int player, int index);
        void GetCardStats(int player, int pos, int index, out int atk, out int def);
    }

    static class AgentIds
    {
        public const int ViewWaitInput = 4, ViewRunDialog = 55, ViewRunList = 56;
        public const int ViewCardHappen = 35, ViewChainSet = 52, ViewRunSummon = 57, ViewRunSpSummon = 58;
        public const int ViewBattleAttack = 12;
        /// <summary>BattleAttack's p3 for an attack on the player; 0-6 are the attacked monster's zone.</summary>
        public const int AttackDirect = 7;
        public const int PosHand = 13, PosExtra = 14, PosDeck = 15, PosGrave = 16, PosBanish = 17, PosSelect = 18;
        public const int CmdAttack = 0, CmdLook = 1, CmdSurrender = 11, CmdDecide = 12, CmdDraw = 13;
        public const int ListBlindSelect = 138;
        public static readonly string[] Commands = { "Attack with", "Look at", "Special Summon", "Activate", "Normal Summon",
            "Flip Summon", "Set (monster)", "Set", "Pendulum Summon with", "Change to Attack Position:", "Change to Defense Position:",
            "Surrender", "Choose", "Draw" };
        public static readonly string[] Phases = { "Draw Phase", "Standby Phase", "Main Phase 1", "Battle Phase", "Main Phase 2", "End Phase" };

        public static string Zone(int pos)
        {
            if (pos <= 4) return "Monster Zone " + (pos + 1);
            if (pos <= 6) return "Extra Monster Zone " + (pos == 5 ? "L" : "R");
            if (pos <= 11) return "Spell/Trap Zone " + (pos - 6);
            switch (pos)
            {
                case 12: return "Field Zone";
                case PosHand: return "hand";
                case PosExtra: return "Extra Deck";
                case PosDeck: return "Deck";
                case PosGrave: return "GY";
                case PosBanish: return "banished";
                default: return "selection";
            }
        }

        public static string Phase(int phase)
        {
            return phase >= 0 && phase < Phases.Length ? Phases[phase] : "phase " + phase;
        }
    }

    /// <summary>English card names, card texts and duel messages from YgoMaster/Data/CardData (shipped with every install).</summary>
    sealed class AgentCardText
    {
        sealed class Entry { public string Name, Desc; public int PropA, PropB; }
        string[] messages = new string[0];
        static readonly string[] Kinds = { "Normal", "Effect", "Fusion", "Fusion/Effect", "Ritual", "Ritual/Effect", "Toon", "Spirit",
            "Union", "Gemini", "Token", "God", "Dummy", "Spell", "Trap", "Tuner", "Tuner/Effect", "Synchro", "Synchro/Effect",
            "Synchro/Tuner", "Dark Tuner", "Dark Synchro", "Xyz", "Xyz/Effect", "Flip", "Pendulum", "Pendulum/Effect",
            // 27 on, in the order of the upstream mod's CardKind list: the kinds whose monsters cannot be Normal Summoned
            // or Set (many boss monsters are kind 27) and the mixed kinds. Without a name here a card showed "kind 27".
            "Effect, Special Summon only", "Toon, Special Summon only", "Spirit, Special Summon only", "Tuner/Effect, Special Summon only",
            "Dark Tuner, Special Summon only", "Flip/Tuner", "Pendulum/Tuner", "Xyz/Pendulum", "Pendulum/Flip", "Synchro/Pendulum",
            "Union/Tuner", "Ritual/Spirit", "Fusion/Tuner", "Pendulum/Effect, Special Summon only", "Fusion/Pendulum",
            "Link", "Link/Effect", "Pendulum/Tuner (Normal)", "Pendulum/Spirit" };
        readonly Dictionary<int, Entry> cards = new Dictionary<int, Entry>();

        public AgentCardText() { }

        public static AgentCardText Load(string cardDataDir)
        {
            var text = new AgentCardText();
            string lang = Path.Combine(cardDataDir, "en-US");
            byte[] indx = File.ReadAllBytes(Path.Combine(lang, "CARD_Indx.bytes"));
            byte[] names = File.ReadAllBytes(Path.Combine(lang, "CARD_Name.bytes"));
            byte[] descs = File.ReadAllBytes(Path.Combine(lang, "CARD_Desc.bytes"));
            byte[] props = File.ReadAllBytes(Path.Combine(cardDataDir, "#", "CARD_Prop.bytes"));
            // CARD_Indx holds (name offset, desc offset) pairs; the last pair only marks the end.
            int count = indx.Length / 8 - 1;
            for (int i = 0; i < count && (i + 1) * 8 <= props.Length; i++)
            {
                int propA = BitConverter.ToInt32(props, i * 8), propB = BitConverter.ToInt32(props, i * 8 + 4);
                int id = propA & 0xFFFF;
                if (id <= 0) continue;
                text.cards[id] = new Entry
                {
                    Name = ReadString(names, BitConverter.ToInt32(indx, i * 8)),
                    Desc = ReadString(descs, BitConverter.ToInt32(indx, i * 8 + 4)),
                    PropA = propA,
                    PropB = propB
                };
            }
            // DLG_Indx holds one offset per duel message id into DLG_Text.
            string dlgIndx = Path.Combine(lang, "DLG_Indx.bytes"), dlgText = Path.Combine(lang, "DLG_Text.bytes");
            if (File.Exists(dlgIndx) && File.Exists(dlgText))
            {
                byte[] offsets = File.ReadAllBytes(dlgIndx), body = File.ReadAllBytes(dlgText);
                text.messages = new string[offsets.Length / 4];
                for (int i = 0; i < text.messages.Length; i++) text.messages[i] = Clean(ReadString(body, BitConverter.ToInt32(offsets, i * 4)));
            }
            return text;
        }

        /// <summary>Removes the colour markup (@0..@9) of duel messages.</summary>
        static string Clean(string message)
        {
            var s = new StringBuilder(message.Length);
            for (int i = 0; i < message.Length; i++)
            {
                if (message[i] == '@' && i + 1 < message.Length && char.IsDigit(message[i + 1])) { i++; continue; }
                s.Append(message[i]);
            }
            return s.ToString().Replace("\r", "").Replace("\n", " ").Trim();
        }

        public void AddMessage(int id, string message)
        {
            if (id >= messages.Length) Array.Resize(ref messages, id + 1);
            messages[id] = message;
        }

        /// <summary>The duel message with this id, or "" when unknown.</summary>
        public string Message(int id)
        {
            return id > 0 && id < messages.Length && messages[id] != null ? messages[id] : "";
        }

        public bool IsCard(int id) { return cards.ContainsKey(id); }

        static string ReadString(byte[] data, int offset)
        {
            if (offset < 0 || offset >= data.Length) return "";
            int end = Array.IndexOf<byte>(data, 0, offset);
            if (end < 0) end = data.Length;
            return Encoding.UTF8.GetString(data, offset, end - offset);
        }

        public void Add(int id, string name, string desc)
        {
            cards[id] = new Entry { Name = name, Desc = desc };
        }

        /// <summary>When set, Name returns a placeholder (TokenStart, the card id, TokenEnd) that the game client
        /// replaces with the name in the game's language before the text leaves the game
        /// (AdvisorText.ReplaceNames). The harness leaves it off and sees the English names.</summary>
        public bool NameTokens;
        public const char TokenStart = '\u0001', TokenEnd = '\u0002';

        public string Name(int id)
        {
            if (NameTokens && id > 0) return TokenStart + id.ToString() + TokenEnd;
            return EnglishName(id);
        }

        public string EnglishName(int id)
        {
            Entry e;
            return cards.TryGetValue(id, out e) && !string.IsNullOrEmpty(e.Name) ? e.Name : "Card " + id;
        }

        public string Info(int id)
        {
            Entry e;
            if (!cards.TryGetValue(id, out e)) return "";
            int kind = (e.PropA >> 16) & 0x3F;
            if (e.PropA == 0) return e.Desc;
            string head;
            if (kind == 13) head = "Spell";
            else if (kind == 14) head = "Trap";
            else
            {
                int level = (e.PropA >> 26) & 0xF;
                // A Link monster (kinds 42 and 43) keeps its Link Rating where the others keep their Level or Rank, and
                // its arrows where they keep DEF; a stat of 0x1FF is a "?" (read from the game's card data, 2026-12-10).
                bool link = kind == KindLink || kind == KindLinkEffect;
                string name = kind < Kinds.Length ? Kinds[kind] : kind == KindLink ? "Link" : kind == KindLinkEffect ? "Link/Effect" : "kind " + kind;
                head = "Monster (" + name + ") " + (link ? "Link " : "Level/Rank ") + level + " ATK " + Stat(e.PropB & 0x1FF) +
                    (link ? "" : " DEF " + Stat((e.PropB >> 9) & 0x1FF));
            }
            return head + ". " + e.Desc.Replace("\r", "").Replace("\n", " ");
        }

        const int KindLink = 42, KindLinkEffect = 43;
        public bool KindKnown(int id) { Entry e; return cards.TryGetValue(id, out e) && e.PropA != 0; }
        public bool IsLink(int id)
        {
            Entry e;
            if (!cards.TryGetValue(id, out e) || e.PropA == 0) return false;
            int kind = (e.PropA >> 16) & 0x3F;
            return kind == KindLink || kind == KindLinkEffect;
        }
        static string Stat(int raw) { return raw == 0x1FF ? "?" : (raw * 10).ToString(); }
    }

    sealed class AgentCard
    {
        public int Owner, Pos, Index, Uid, CardId;
        public bool FaceUp, Defense, Visible;
        public int Atk, Def;
    }

    /// <summary>One seat's view of the duel. Deck cards keep only their unique ids (for ownership
    /// checks), never their card ids.</summary>
    sealed class AgentBoard
    {
        public int Me, Turn, TurnPlayer, Phase;
        public readonly int[] LP = new int[2];
        public readonly int[,] Counts = new int[2, 19];
        public readonly List<AgentCard> Cards = new List<AgentCard>();
        public readonly HashSet<int>[] DeckUids = { new HashSet<int>(), new HashSet<int>() };

        public int Rival { get { return 1 - Me; } }

        public static AgentBoard Read(IAgentReader e, int me)
        {
            var b = new AgentBoard { Me = me, Turn = e.GetTurnNum(), TurnPlayer = e.WhichTurnNow(), Phase = e.GetCurrentPhase() };
            for (int owner = 0; owner < 2; owner++)
            {
                b.LP[owner] = e.GetLP(owner);
                for (int pos = 0; pos <= AgentIds.PosBanish; pos++)
                {
                    int n = Math.Max(0, e.GetCardNum(owner, pos));
                    b.Counts[owner, pos] = n;
                    if (pos == AgentIds.PosDeck)
                    {
                        for (int i = 0; i < n; i++) b.DeckUids[owner].Add(e.GetCardUniqueID(owner, pos, i));
                        continue;
                    }
                    // A field zone holds one card at index 0; its uid tells whether the zone is occupied.
                    int m = pos <= 12 ? 1 : n;
                    for (int i = 0; i < m; i++)
                    {
                        int uid = e.GetCardUniqueID(owner, pos, i);
                        if (pos <= 12) b.Counts[owner, pos] = uid != 0 ? 1 : 0;
                        if (uid == 0) continue;
                        var c = new AgentCard { Owner = owner, Pos = pos, Index = i, Uid = uid, FaceUp = e.GetCardFace(owner, pos, i) != 0 };
                        c.Defense = pos <= 12 && e.GetCardTurn(owner, pos, i) != 0;
                        c.Visible = owner == me || IsPublic(e, c);
                        if (c.Visible)
                        {
                            c.CardId = e.GetCardIDByUniqueID(uid);
                            if (pos <= 12) e.GetCardStats(owner, pos, i, out c.Atk, out c.Def);
                        }
                        b.Cards.Add(c);
                    }
                }
            }
            return b;
        }

        // Public for the opponent: graveyard cards, face-up field/banished/Extra Deck cards, revealed hand cards.
        static bool IsPublic(IAgentReader e, AgentCard c)
        {
            if (c.Pos == AgentIds.PosGrave) return true;
            if (c.Pos == AgentIds.PosHand) return e.GetHandCardOpen(c.Owner, c.Index);
            return c.FaceUp;
        }

        public AgentCard At(int owner, int pos, int index)
        {
            foreach (var c in Cards) if (c.Owner == owner && c.Pos == pos && (pos <= 12 || c.Index == index)) return c;
            return null;
        }

        public AgentCard ByUid(int uid)
        {
            foreach (var c in Cards) if (c.Uid == uid) return c;
            return null;
        }

        public string Side(int owner) { return owner == Me ? "your" : "opponent's"; }

        /// <summary>Compact state key for the repeat guard; it is never put into prompt text.</summary>
        public string Fingerprint()
        {
            var s = new StringBuilder();
            s.Append(Turn).Append('/').Append(Phase).Append('/').Append(LP[0]).Append('/').Append(LP[1]);
            for (int owner = 0; owner < 2; owner++)
                for (int pos = 0; pos <= AgentIds.PosBanish; pos++) s.Append(',').Append(Counts[owner, pos]);
            foreach (var c in Cards)
                if (c.Pos <= 12) s.Append(';').Append(c.Uid).Append(c.FaceUp ? 'u' : 'd').Append(c.Defense ? 'D' : 'A').Append(c.Atk).Append('/').Append(c.Def);
            return s.ToString();
        }

        public string Describe(AgentCard c, AgentCardText text, bool withZone)
        {
            string zone = withZone ? " (" + Side(c.Owner) + " " + AgentIds.Zone(c.Pos) + ")" : "";
            if (!c.Visible)
            {
                if (c.Pos == AgentIds.PosHand) return "a card in the opponent's hand" + (withZone ? "" : "");
                return "a face-down card" + zone;
            }
            var s = new StringBuilder("\"" + text.Name(c.CardId) + "\"");
            if (c.Pos <= 12)
            {
                bool spellZone = c.Pos >= 7;
                if (!c.FaceUp) s.Append(" [set" + (spellZone ? "" : c.Defense ? ", face-down DEF" : "") + "]");
                // A Link Monster has no DEF and no Defense Position; the engine still reports a second number for it.
                // A card whose kind is not known (no card data loaded) may be one: in Attack Position it shows its
                // ATK alone. In Defense Position it cannot be a Link Monster.
                else if (!spellZone && (text.IsLink(c.CardId) || (!c.Defense && !text.KindKnown(c.CardId)))) s.Append(" [ATK " + c.Atk + "]");
                else if (!spellZone) s.Append(" [" + (c.Defense ? "DEF" : "ATK") + " " + c.Atk + "/" + c.Def + "]");
            }
            return s + zone;
        }

        // Label for a command target given by owner/position/index (the engine's coordinates).
        public string DescribeAt(int owner, int pos, int index, AgentCardText text)
        {
            if (pos == AgentIds.PosDeck) return Side(owner) + " Deck";
            if (pos == AgentIds.PosSelect) return Side(owner) + " card in selection #" + (index + 1);
            var c = At(owner, pos, index);
            if (c == null) return Side(owner) + " " + AgentIds.Zone(pos) + (pos > 12 ? " #" + (index + 1) : " (empty)");
            return Describe(c, text, true);
        }
    }

    /// <summary>The seat's deck list, captured once at the start of the duel as counts per card id.</summary>
    sealed class AgentDeckList
    {
        public readonly SortedDictionary<int, int> Main = new SortedDictionary<int, int>();
        public readonly SortedDictionary<int, int> Extra = new SortedDictionary<int, int>();

        public static AgentDeckList Capture(IAgentReader e, int me)
        {
            var d = new AgentDeckList();
            for (int pos = 0; pos <= AgentIds.PosBanish; pos++)
            {
                int n = pos <= 12 ? Math.Min(1, e.GetCardNum(me, pos)) : e.GetCardNum(me, pos);
                for (int i = 0; i < n; i++)
                {
                    int uid = e.GetCardUniqueID(me, pos, i);
                    if (uid == 0) continue;
                    int id = e.GetCardIDByUniqueID(uid);
                    if (id <= 0) continue;
                    var target = pos == AgentIds.PosExtra ? d.Extra : d.Main;
                    int count;
                    target.TryGetValue(id, out count);
                    target[id] = count + 1;
                }
            }
            return d;
        }

        public bool IsEmpty { get { return Main.Count == 0 && Extra.Count == 0; } }

        public IEnumerable<int> Ids { get { return Main.Keys.Concat(Extra.Keys); } }

        public string Render(AgentCardText text)
        {
            var s = new StringBuilder();
            s.Append("Main Deck: ").Append(string.Join(", ", Main.Select(x => x.Value + "x \"" + text.Name(x.Key) + "\"").ToArray())).Append('\n');
            s.Append("Extra Deck: ").Append(string.Join(", ", Extra.Select(x => x.Value + "x \"" + text.Name(x.Key) + "\"").ToArray()));
            return s.ToString();
        }
    }

    /// <summary>Duel events, derived only from changes between two filtered boards and from engine announcements
    /// about cards the seat sees on the board read with the same event.</summary>
    sealed class AgentTimeline
    {
        readonly List<string> lines = new List<string>();
        AgentBoard last, previous;
        int happenLine = -1, happenEffect = -1, happenOwner = -1;
        /// <summary>Lines kept (the oldest go first); Dropped counts the lines removed since the last Reset.</summary>
        public int Keep = 40;
        public int Dropped { get; private set; }

        public void Reset() { lines.Clear(); last = null; previous = null; happenLine = -1; happenEffect = -1; happenOwner = -1; Dropped = 0; }

        public IList<string> Lines { get { return lines; } }

        public void Observe(AgentBoard now, AgentCardText text)
        {
            var before = last;
            last = now;
            previous = before;
            if (before == null) return;
            string who = now.TurnPlayer == now.Me ? "your" : "the opponent's";
            if (now.Turn != before.Turn) Add("Turn " + (now.Turn + 1) + " (" + who + " turn) begins.");
            if (now.Phase != before.Phase && now.Phase >= 0 && now.Phase < AgentIds.Phases.Length) Add(AgentIds.Phase(now.Phase) + ".");
            for (int owner = 0; owner < 2; owner++)
            {
                string side = owner == now.Me ? "You" : "Opponent";
                if (now.LP[owner] != before.LP[owner]) Add(side + ": LP " + before.LP[owner] + " -> " + now.LP[owner] + ".");
                for (int pos = 0; pos <= 12; pos++)
                {
                    var a = before.At(owner, pos, 0);
                    var c = now.At(owner, pos, 0);
                    if (a == null && c == null) continue;
                    if (a != null && c != null && a.Uid == c.Uid && a.FaceUp == c.FaceUp && a.Defense == c.Defense && a.CardId == c.CardId) continue;
                    if (c == null) Add(side + ": " + now.Describe(a, text, false) + " left " + AgentIds.Zone(pos) + ".");
                    else Add(side + ": " + now.Describe(c, text, false) + " is now in " + AgentIds.Zone(pos) + ".");
                }
                foreach (int pos in new[] { AgentIds.PosGrave, AgentIds.PosBanish })
                {
                    var seen = new HashSet<int>(before.Cards.Where(x => x.Owner == owner && x.Pos == pos).Select(x => x.Uid));
                    foreach (var c in now.Cards.Where(x => x.Owner == owner && x.Pos == pos && !seen.Contains(x.Uid)))
                        Add(side + ": " + now.Describe(c, text, false) + " went to the " + AgentIds.Zone(pos) + ".");
                }
                foreach (int pos in new[] { AgentIds.PosHand, AgentIds.PosDeck, AgentIds.PosExtra })
                {
                    int x = before.Counts[owner, pos], y = now.Counts[owner, pos];
                    if (x != y) Add(side + ": " + AgentIds.Zone(pos) + " " + x + " -> " + y + " cards.");
                }
            }
        }

        /// <summary>
        /// Engine announcements a board difference does not show, read from headless duel.dll runs (188 duels,
        /// 2026-12-11). In CardHappen (35), ChainSet (52), RunSummon (57) and RunSpSummon (58) bit 0 of p1 is the
        /// player. CardHappen carries the activating card's id in p2, its effect in the low 16 bits of p3 and the card's
        /// place in p1 above the player (bits 1-5 the position, bits 6-13 the index; position 18 names no place), read
        /// whether or not bit 0x4000 of p1 is set. ChainSet carries that effect in the high 16 bits of p3 and the chain
        /// link in the low 16 bits; the summons carry the summoned card's unique id in p2.
        /// Every line says who acted where the engine says so. An activation and a summon take the player from their
        /// own event; a chain link that cannot join its activation's line (other lines came between) takes the player of
        /// that activation, and one that follows no activation of its effect, which no duel showed, names nobody. A
        /// summon names the side that holds the summoned card; when the card is no longer on the board read, the
        /// event's player, which was the holder in every summon of those duels.
        /// A card is named only when <paramref name="now"/> shows this seat that card at the place the event names
        /// (without a place: only the seat's own card; the other player's stays unnamed, since a copy they show elsewhere
        /// says nothing about the one that activated), so a line never names a card the seat
        /// cannot see: neither the seat's own copy nor one the player shows elsewhere names a card at a hidden place.
        /// Of the 6,905 activations that named a place, all but 10 had the activating card there, shown to the other
        /// seat; in those 10 it had moved on and the line names no card. Whether a room, where the board may be read
        /// later than the event, leaves more of them unnamed is not known. Call after Observe with the board read for
        /// the same event, so the moves that led to the announcement come first.
        /// BattleAttack (12), read from 2,831 such events of 188 headless duels (2026-12-11): the low byte of p1 is the
        /// attacking player and the next byte the attacker's zone; p2 is the other player; p3 is -1 while only the
        /// attacker is chosen (no line), the attacked monster's zone (0-6), or 7 for a direct attack. In every event
        /// the attacker stood at that zone, and so did the target of an attack on a monster. The line names the
        /// monster this seat sees at the zone on the board read for the event, else on the board before it (the
        /// battle may already have removed it); a face-down target stays "a face-down monster".
        /// </summary>
        public void Announce(AgentBoard now, int view, int p1, int p2, int p3, AgentCardText text)
        {
            if (view == AgentIds.ViewCardHappen)
            {
                int owner = p1 & 1, pos = (p1 >> 1) & 0x1F, index = (p1 >> 6) & 0xFF;
                bool placed = pos <= AgentIds.PosBanish, shown = false;
                foreach (var x in now.Cards)
                {
                    if (!x.Visible || x.CardId <= 0 || x.CardId != p2 || x.Owner != owner) continue;
                    if (placed ? x.Pos == pos && x.Index == index : owner == now.Me) shown = true;
                }
                Add(Who(now, owner) + ": " + (shown ? "\"" + text.Name(p2) + "\"" : "a card") + " activates its effect.");
                happenLine = lines.Count - 1;
                happenEffect = p3 & 0xFFFF;
                happenOwner = owner;
            }
            else if (view == AgentIds.ViewChainSet)
            {
                string link = "Chain Link " + (p3 & 0xFFFF);
                bool follows = happenOwner >= 0 && ((p3 >> 16) & 0xFFFF) == happenEffect;
                if (follows && happenLine >= 0 && happenLine == lines.Count - 1)
                    lines[happenLine] = lines[happenLine].TrimEnd('.') + " (" + link + ").";
                else Add((follows ? Who(now, happenOwner) + ": " : "") + link + ".");
                happenLine = -1;
                happenOwner = -1;
            }
            else if (view == AgentIds.ViewBattleAttack) Attack(now, p1, p2, p3, text);
            else if (view == AgentIds.ViewRunSummon || view == AgentIds.ViewRunSpSummon)
            {
                var c = now.ByUid(p2);
                string kind = view == AgentIds.ViewRunSummon ? "Normal Summon" : "Special Summon";
                if (c == null) Add(Who(now, p1 & 1) + ": " + kind + ".");
                else Add(Who(now, c.Owner) + ": " + kind + (c.Visible ? " of \"" + text.Name(c.CardId) + "\"" : "") + ".");
            }
        }

        void Attack(AgentBoard now, int p1, int p2, int p3, AgentCardText text)
        {
            if (p3 < 0) return;
            int owner = p1 & 0xFF, pos = (p1 >> 8) & 0xFF;
            if (owner > 1 || pos > 6) return;
            string target;
            if (p3 == AgentIds.AttackDirect) target = null;
            else if ((p2 == 0 || p2 == 1) && p3 <= 6) target = Monster(now, p2, p3, text) + " (" + AgentIds.Zone(p3) + ")";
            else return;
            Add(Who(now, owner) + ": " + Monster(now, owner, pos, text) + (target == null ? " attacks directly." : " attacks " + target + "."));
        }

        // The monster at a zone as this seat sees it, on the board of the event or the one before it.
        string Monster(AgentBoard now, int owner, int pos, AgentCardText text)
        {
            var c = now.At(owner, pos, 0);
            if (c == null && previous != null) c = previous.At(owner, pos, 0);
            if (c == null) return "a monster";
            return c.Visible && c.CardId > 0 ? "\"" + text.Name(c.CardId) + "\"" : "a face-down monster";
        }

        static string Who(AgentBoard b, int owner) { return owner == b.Me ? "You" : "Opponent"; }

        public void Add(string line)
        {
            lines.Add(line);
            if (lines.Count > Keep)
            {
                int n = lines.Count - Keep;
                lines.RemoveRange(0, n);
                Dropped += n;
                happenLine -= n;
            }
        }
    }

    /// <summary>Whose process serves a named pipe this process has connected to. The advice pipe's name holds the
    /// user's SID, but a name proves nothing: while no launcher listens, a process of another Windows account can
    /// create it and would be handed the seat's hand, set cards and deck. The launcher's own access rules protect only
    /// the pipe the launcher created.</summary>
    static class AgentPipe
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
        const uint ProcessQueryLimitedInformation = 0x1000, TokenQuery = 0x0008;

        /// <summary>True only when the process at the pipe's server end is known to run as <paramref name="user"/>;
        /// false also when that cannot be found out (the process is gone, or its token cannot be opened).</summary>
        public static bool ServedBy(PipeStream pipe, SecurityIdentifier user)
        {
            try
            {
                uint pid;
                if (user == null || !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid)) return false;
                IntPtr process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                if (process == IntPtr.Zero) return false;
                try
                {
                    IntPtr token;
                    if (!OpenProcessToken(process, TokenQuery, out token)) return false;
                    try
                    {
                        using (var identity = new WindowsIdentity(token)) return user.Equals(identity.User);
                    }
                    finally { CloseHandle(token); }
                }
                finally { CloseHandle(process); }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>The text the advice window injects: the seat's deck with its card texts (fixed for a duel) and the
    /// current situation. The paused agent's decision prompt (AgentText, harness only) is built on Situation.</summary>
    static class AdvisorText
    {
        /// <summary>The seat's deck list and the texts of its cards, or "" before the deck is known.</summary>
        public static string Deck(AgentDeckList deck, AgentCardText text)
        {
            if (deck == null || deck.IsEmpty) return "";
            var s = new StringBuilder();
            s.Append("Your deck list for this duel (card counts, not order):\n").Append(deck.Render(text)).Append('\n');
            s.Append("\nTexts of the cards in your deck:\n");
            foreach (int id in deck.Ids.Distinct())
            {
                string info = text.Info(id);
                if (info.Length > 0) s.Append("\"").Append(text.Name(id)).Append("\": ").Append(info).Append('\n');
            }
            return s.ToString();
        }

        /// <summary>The board as this seat sees it, the duel's events so far and the texts of the other visible
        /// cards (the opponent's public cards, tokens); texts of the seat's own deck are in Deck.</summary>
        public static string Situation(AgentBoard b, AgentTimeline timeline, AgentCardText text, AgentDeckList deck)
        {
            var s = new StringBuilder();
            s.Append("Turn ").Append(b.Turn + 1).Append(" (").Append(b.TurnPlayer == b.Me ? "your" : "opponent's").Append(" turn), ")
             .Append(AgentIds.Phase(b.Phase)).Append(". LP: you ").Append(b.LP[b.Me]).Append(", opponent ").Append(b.LP[b.Rival]).Append(".\n");
            foreach (int owner in new[] { b.Me, b.Rival })
            {
                bool mine = owner == b.Me;
                s.Append(mine ? "\nYOU\n" : "\nOPPONENT\n");
                var hand = b.Cards.Where(c => c.Owner == owner && c.Pos == AgentIds.PosHand).ToList();
                s.Append("Hand (").Append(b.Counts[owner, AgentIds.PosHand]).Append(")");
                var shown = hand.Where(c => c.Visible).Select(c => b.Describe(c, text, false)).ToArray();
                if (shown.Length > 0) s.Append(mine ? ": " : ", revealed: ").Append(string.Join(", ", shown));
                s.Append('\n');
                var field = b.Cards.Where(c => c.Owner == owner && c.Pos <= 12).OrderBy(c => c.Pos).ToList();
                s.Append("Field: ");
                s.Append(field.Count == 0 ? "empty" : string.Join("; ", field.Select(c => AgentIds.Zone(c.Pos) + ": " + b.Describe(c, text, false)).ToArray()));
                s.Append('\n');
                foreach (int pos in new[] { AgentIds.PosGrave, AgentIds.PosBanish })
                {
                    var pile = b.Cards.Where(c => c.Owner == owner && c.Pos == pos).ToList();
                    s.Append(pos == AgentIds.PosGrave ? "GY (" : "Banished (").Append(b.Counts[owner, pos]).Append(")");
                    if (pile.Count > 0)
                    {
                        // The seat's own banished cards are named either way, so one banished face-down says so. (The
                        // engine reports every GY card face-up.)
                        s.Append(": ").Append(string.Join(", ", pile.Select(c => !c.Visible ? "face-down card" :
                            "\"" + text.Name(c.CardId) + "\"" + (pos == AgentIds.PosBanish && !c.FaceUp ? " [face-down]" : "")).ToArray()));
                    }
                    s.Append('\n');
                }
                s.Append("Deck: ").Append(b.Counts[owner, AgentIds.PosDeck]).Append(" cards. Extra Deck: ").Append(b.Counts[owner, AgentIds.PosExtra]).Append(" cards");
                // The seat's own Extra Deck is listed whole, so its face-up cards (Pendulum Monsters that left the field)
                // are marked; of the opponent's only the face-up ones are listed. The engine also reports a card face-up
                // while an effect shows it to the opponent ("Select the card(s) to show your opponent", then the
                // Confirm dialog); it reads face-down again once that dialog is answered and stays in the Extra Deck.
                var extra = b.Cards.Where(c => c.Owner == owner && c.Pos == AgentIds.PosExtra && c.Visible)
                    .Select(c => "\"" + text.Name(c.CardId) + "\"" + (mine && c.FaceUp ? " [face-up]" : "")).ToArray();
                if (extra.Length > 0) s.Append(mine ? ": " : ", face-up: ").Append(string.Join(", ", extra));
                s.Append(".\n");
            }
            if (timeline != null && timeline.Lines.Count > 0)
            {
                s.Append("\nDuel events so far (oldest first):\n");
                if (timeline.Dropped > 0) s.Append("- (").Append(timeline.Dropped).Append(" earlier events not shown)\n");
                foreach (string line in timeline.Lines) s.Append("- ").Append(line).Append('\n');
            }
            var known = deck != null ? new HashSet<int>(deck.Ids) : new HashSet<int>();
            var ids = new SortedSet<int>(b.Cards.Where(c => c.Visible && c.CardId > 0 && !known.Contains(c.CardId) &&
                (c.Pos <= 12 || c.Pos == AgentIds.PosHand || c.Pos == AgentIds.PosGrave || c.Pos == AgentIds.PosBanish ||
                 c.Pos == AgentIds.PosExtra)).Select(c => c.CardId));
            if (ids.Count > 0)
            {
                s.Append("\nTexts of other visible cards:\n");
                foreach (int id in ids)
                {
                    string info = text.Info(id);
                    if (info.Length > 0) s.Append("\"").Append(text.Name(id)).Append("\": ").Append(info).Append('\n');
                }
            }
            return s.ToString();
        }

        /// <summary>Replaces the name placeholders of AgentCardText.NameTokens with name(card id).</summary>
        public static string ReplaceNames(string raw, Func<int, string> name)
        {
            var s = new StringBuilder(raw.Length + 256);
            int i = 0;
            while (i < raw.Length)
            {
                int start = raw.IndexOf(AgentCardText.TokenStart, i);
                int end = start < 0 ? -1 : raw.IndexOf(AgentCardText.TokenEnd, start + 1);
                if (end < 0)
                {
                    s.Append(raw, i, raw.Length - i);
                    break;
                }
                s.Append(raw, i, start - i);
                int id;
                if (int.TryParse(raw.Substring(start + 1, end - start - 1), out id)) s.Append(name(id));
                else s.Append(raw, start, end - start + 1);
                i = end + 1;
            }
            return s.ToString();
        }
    }
}
