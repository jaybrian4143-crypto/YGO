// LLM advice window, game side. The LLM does not play: nothing in this file answers a decision or sends a duel
// command. It watches the duel this client shows and, once the player has pressed F9 in the game, sends the board as
// this seat sees it, the duel's timeline and the seat's own deck list to the advice window of YGO-LAN.exe on this
// computer (src/LlmAdvisor.cs), which injects them into every question the player asks there.
//
// Hooks (llm-advisor.patch, DuelDll.cs):
// - AdvisorBegin / AdvisorEnd at the start and end of every duel;
// - AdvisorQueue at the start of the RunEffect hook, which sees every engine view this client shows (in a local duel
//   duel.dll calls it from DLL_DuelSysAct; in a PvP room the upstream code runs it for each state the host sends);
// - AdvisorPoll at the start of DLL_DuelSysAct, outside the engine step: F9, then the queued views become timeline
//   lines after one board read through the upstream getter proxies (getters only, see IAgentReader), and a changed
//   board goes out at most every AdvisorIntervalMs.
// From the first duel on, a key thread reads F9 as well, so the key also works where DLL_DuelSysAct does not run: after
// a duel it opens or closes the window of the duel that just ended, whose conversation the launcher may keep until the
// next duel.
// Spectators and replays send nothing. Card names are put into the game's language on the game thread
// (TradeUtils.AddAction); one sender thread writes the messages, in order, to the launcher's pipe.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using IL2CPP;
using YgoMaster;

namespace YgoMasterClient
{
    unsafe static partial class DuelDll
    {
        /// <summary>Board getters through the upstream proxy functions: the host's snapshot in a PvP duel, duel.dll
        /// otherwise.</summary>
        sealed class AdvisorReader : IAgentReader
        {
            public int GetLP(int player) { return DLL_DuelGetLP(player); }
            public int GetTurnNum() { return (int)DLL_DuelGetTurnNum(); }
            public int WhichTurnNow() { return DLL_DuelWhichTurnNow(); }
            public int GetCurrentPhase() { return (int)DLL_DuelGetCurrentPhase(); }
            public int GetCardNum(int player, int pos) { return DLL_DuelGetCardNum(player, pos); }
            public int GetCardUniqueID(int player, int pos, int index) { return DLL_DuelGetCardUniqueID(player, pos, index); }
            public int GetCardIDByUniqueID(int uniqueId) { return (int)DLL_DuelGetCardIDByUniqueID2(uniqueId); }
            public int GetCardFace(int player, int pos, int index) { return DLL_DuelGetCardFace(player, pos, index); }
            public int GetCardTurn(int player, int pos, int index) { return DLL_DuelGetCardTurn(player, pos, index); }
            public bool GetHandCardOpen(int player, int index) { return DLL_DuelGetHandCardOpen(player, index); }
            public void GetCardStats(int player, int pos, int index, out int atk, out int def)
            {
                PvpBasicVal val = default(PvpBasicVal);
                DLL_DuelGetCardBasicVal(player, pos, index, ref val);
                atk = val.Atk;
                def = val.Def;
            }
        }

        const int AdvisorToggleKey = 0x78; // VK_F9
        const int AdvisorIntervalMs = 300;
        const int AdvisorKeyPollMs = 30;
        const int AdvisorOff = 0, AdvisorPending = 1, AdvisorOn = 2;

        static readonly object advisorLock = new object();
        static readonly AdvisorReader advisorReader = new AdvisorReader();
        static readonly AgentTimeline advisorTimeline = new AgentTimeline { Keep = 1000 };
        static readonly List<int[]> advisorViews = new List<int[]>();
        // Names only (no card texts), for the timeline before the card data is loaded or when it cannot be.
        static readonly AgentCardText advisorNoText = new AgentCardText { NameTokens = true };
        static volatile AgentCardText advisorText;
        static volatile bool advisorTextFailed;
        static int advisorTextLoading;
        // Under advisorLock: Begin and End run on the game thread, Queue wherever the engine shows a view, Poll on the
        // duel thread, a press of F9 on the duel thread or the key thread.
        static int advisorState;
        static string advisorDuel = "";
        // InDuel: between AdvisorBegin and AdvisorEnd. EndedDuel: the duel whose end event is the last message about it
        // that went out, so the launcher holds its conversation; "" once a message about another duel has gone out.
        static bool advisorInDuel;
        static string advisorEndedDuel = "";
        static AgentDeckList advisorDeck;
        static string advisorDeckText;
        static AgentBoard advisorBoard;
        static bool advisorDirty;
        static DateTime advisorNextSend;
        // Under advisorKeyLock: the duel thread and the key thread both read F9, and each press counts once. KeyFront:
        // the game window was in front at the last reading.
        static readonly object advisorKeyLock = new object();
        static bool advisorKeyDown, advisorKeyFront;
        // Game thread only.
        static Thread advisorKeyThread;
        // Key thread only.
        static bool advisorKeyFailed;
        // Set once; every thread finds the same value.
        static int advisorProcessId;
        // Set by the first F9 in this game process: nothing leaves the game before the player asks for the window.
        static volatile bool advisorLinked;
        // Game thread only.
        static readonly Dictionary<int, string> advisorNames = new Dictionary<int, string>();
        static IL2Class advisorContent;
        static IL2Method advisorGetName;

        [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
        static extern short AdvisorGetAsyncKeyState(int key);
        [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
        static extern IntPtr AdvisorGetForegroundWindow();
        [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
        static extern uint AdvisorGetWindowThreadProcessId(IntPtr window, out uint processId);

        /// <summary>Start of every duel: a seat in a PvP room or a local duel gets a new timeline; spectators and
        /// replays get none.</summary>
        static void AdvisorBegin(GameMode gameMode)
        {
            lock (advisorLock)
            {
                AdvisorClear();
                bool seat = !IsPvpSpectator && gameMode != GameMode.Audience && gameMode != GameMode.Replay && (MyID == 0 || MyID == 1);
                advisorState = seat ? AdvisorPending : AdvisorOff;
                advisorDuel = seat ? Guid.NewGuid().ToString("N").Substring(0, 12) : "";
                advisorInDuel = true;
            }
            if (advisorKeyThread == null)
            {
                advisorKeyThread = new Thread(AdvisorWatchKeys) { IsBackground = true, Name = "LLM advisor keys" };
                advisorKeyThread.Start();
            }
            AdvisorLoadText();
        }

        /// <summary>End of every duel: the last board goes out if it has not yet, then the window learns the duel ended.</summary>
        static void AdvisorEnd()
        {
            lock (advisorLock)
            {
                if (advisorState == AdvisorOn && advisorLinked)
                {
                    if (advisorDirty)
                    {
                        AdvisorSendSnapshot();
                    }
                    AdvisorPost(AdvisorEvent("end"), null);
                }
                AdvisorClear();
                advisorState = AdvisorOff;
                advisorInDuel = false;
            }
        }

        static void AdvisorClear()
        {
            advisorTimeline.Reset();
            advisorViews.Clear();
            advisorDeck = null;
            advisorDeckText = null;
            advisorBoard = null;
            advisorDirty = false;
            advisorNextSend = DateTime.MinValue;
        }

        static void AdvisorLoadText()
        {
            if (advisorText != null || advisorTextFailed || Interlocked.Exchange(ref advisorTextLoading, 1) != 0)
            {
                return;
            }
            var thread = new Thread(() =>
            {
                try
                {
                    var text = AgentCardText.Load(Path.Combine(Program.DataDir, "CardData"));
                    text.NameTokens = true;
                    advisorText = text;
                }
                catch (Exception e)
                {
                    // The advice then carries card names without card texts.
                    advisorTextFailed = true;
                    Log("[LLM] advisor card text not loaded: " + e.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref advisorTextLoading, 0);
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        /// <summary>Start of the RunEffect hook: remembers the view for the next AdvisorPoll. Views that change
        /// nothing on the board are left out.</summary>
        static void AdvisorQueue(int id, int param1, int param2, int param3)
        {
            DuelViewType view = (DuelViewType)id;
            if (view == DuelViewType.WaitFrame || view == DuelViewType.CursorSet || view == DuelViewType.BgmUpdate || view == DuelViewType.CpuThinking)
            {
                return;
            }
            lock (advisorLock)
            {
                if (advisorState != AdvisorOff && advisorViews.Count < 512)
                {
                    advisorViews.Add(new[] { id, param1, param2, param3 });
                }
            }
        }

        /// <summary>Start of DLL_DuelSysAct (duel thread), before the engine steps or the next host state is taken.</summary>
        static void AdvisorPoll()
        {
            try
            {
                AdvisorPollKey();
                lock (advisorLock)
                {
                    AdvisorStep();
                }
            }
            catch (Exception e)
            {
                // An exception must not leave the duel thread through the game's native caller; the advisor stops for
                // the rest of this duel.
                Log("[LLM] advisor stopped: " + e);
                lock (advisorLock)
                {
                    advisorState = AdvisorOff;
                    advisorViews.Clear();
                }
            }
        }

        /// <summary>Inside advisorLock: turns the queued views into timeline lines and sends a changed board.</summary>
        static void AdvisorStep()
        {
            if (advisorState == AdvisorOff)
            {
                return;
            }
            int[][] views = advisorViews.ToArray();
            advisorViews.Clear();
            if (advisorState == AdvisorPending)
            {
                if (views.Length == 0)
                {
                    return;
                }
                // A local engine also plays replays back; those get no advice.
                if (!IsPvpDuel && DLL_DuelIsReplayMode() != 0)
                {
                    advisorState = AdvisorOff;
                    return;
                }
                advisorState = AdvisorOn;
                if (advisorLinked)
                {
                    AdvisorPost(AdvisorEvent("begin"), null);
                }
            }
            AgentCardText text = advisorText ?? advisorNoText;
            if (views.Length > 0)
            {
                if ((advisorDeck == null || advisorDeck.IsEmpty) && advisorReader.GetCardNum(MyID, AgentIds.PosDeck) > 0)
                {
                    advisorDeck = AgentDeckList.Capture(advisorReader, MyID);
                }
                AgentBoard board = AgentBoard.Read(advisorReader, MyID);
                advisorTimeline.Observe(board, text);
                foreach (int[] v in views)
                {
                    advisorTimeline.Announce(board, v[0], v[1], v[2], v[3], text);
                }
                advisorBoard = board;
                advisorDirty = true;
            }
            if (advisorLinked && advisorDirty && DateTime.UtcNow >= advisorNextSend && (advisorText != null || advisorTextFailed))
            {
                advisorNextSend = DateTime.UtcNow.AddMilliseconds(AdvisorIntervalMs);
                AdvisorSendSnapshot();
            }
        }

        /// <summary>Inside advisorLock: builds the snapshot texts (card names as placeholders) and posts them.</summary>
        static void AdvisorSendSnapshot()
        {
            AgentBoard board = advisorBoard;
            if (board == null)
            {
                return;
            }
            AgentCardText text = advisorText ?? advisorNoText;
            advisorDirty = false;
            if (advisorDeckText == null && advisorDeck != null && !advisorDeck.IsEmpty)
            {
                advisorDeckText = AdvisorText.Deck(advisorDeck, text);
            }
            var message = new Dictionary<string, object>
            {
                { "type", "advisor-snapshot" },
                { "pid", AdvisorProcessId() },
                { "duel", advisorDuel },
                { "seat", board.Me },
                { "turn", board.Turn + 1 },
                { "phase", board.Phase },
                { "myTurn", board.TurnPlayer == board.Me },
                { "deck", advisorDeckText ?? "" },
                { "situation", AdvisorText.Situation(board, advisorTimeline, text, advisorDeck) }
            };
            AdvisorPost(message, text);
        }

        static Dictionary<string, object> AdvisorEvent(string name)
        {
            return AdvisorEvent(name, advisorDuel);
        }

        static Dictionary<string, object> AdvisorEvent(string name, string duel)
        {
            return new Dictionary<string, object>
            {
                { "type", "advisor-event" },
                { "pid", AdvisorProcessId() },
                { "duel", duel },
                { "event", name }
            };
        }

        /// <summary>Inside advisorLock, like every caller: hands a message to the game thread, which puts the card names
        /// into the game's language (for a snapshot) and queues it for the sender. Messages keep their order.</summary>
        static void AdvisorPost(Dictionary<string, object> message, AgentCardText text)
        {
            // What the launcher holds once this message is through: an end leaves it that duel's conversation, and a
            // message about another duel takes its place.
            string duel = message["duel"] as string ?? "";
            if ((message["type"] as string) == "advisor-event" && (message["event"] as string) == "end")
            {
                advisorEndedDuel = duel;
            }
            else if (duel != advisorEndedDuel)
            {
                advisorEndedDuel = "";
            }
            TradeUtils.AddAction(() =>
            {
                try
                {
                    if (text != null)
                    {
                        Func<int, string> name = id => AdvisorName(id, text);
                        message["deck"] = AdvisorText.ReplaceNames((string)message["deck"], name);
                        message["situation"] = AdvisorText.ReplaceNames((string)message["situation"], name);
                    }
                    AdvisorSender.Enqueue(message, text != null);
                }
                catch (Exception e)
                {
                    Log("[LLM] advisor message not sent: " + e.Message);
                }
            });
        }

        /// <summary>Game thread: "name in the game's language / English name", or one of them when they are the same
        /// or only one is known.</summary>
        static string AdvisorName(int id, AgentCardText text)
        {
            string name;
            if (advisorNames.TryGetValue(id, out name))
            {
                return name;
            }
            string english = text.EnglishName(id);
            string local = AdvisorGameName(id);
            if (string.IsNullOrEmpty(local))
            {
                // Not cached: the game's card data may not be ready yet.
                return english;
            }
            name = !text.IsCard(id) || local == english ? local : local + " / " + english;
            advisorNames[id] = name;
            return name;
        }

        /// <summary>Game thread: the card's name in the game's language (YgomGame.Card.Content, as the upstream deck
        /// editor reads it), or null.</summary>
        static string AdvisorGameName(int cardId)
        {
            try
            {
                if (advisorGetName == null)
                {
                    IL2Assembly assembly = Assembler.GetAssembly("Assembly-CSharp");
                    advisorContent = assembly.GetClass("Content", "YgomGame.Card");
                    advisorGetName = advisorContent.GetMethod("GetName");
                }
                IntPtr instance = advisorContent.GetField("s_instance").GetValue().ptr;
                if (instance == IntPtr.Zero)
                {
                    return null;
                }
                bool replaceAlnum = true;
                IL2Object value = advisorGetName.Invoke(instance, new IntPtr[] { new IntPtr(&cardId), new IntPtr(&replaceAlnum) });
                return value != null ? value.GetValueObj<string>() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>F9 in the game window opens or closes the advice window. In a duel the first press links this game
        /// to the launcher, and every press sends the current board at once: a launcher restarted during the duel has
        /// lost it, and the game cannot tell. Between duels a press opens or closes the window of the duel that just
        /// ended, as long as the launcher holds its conversation. The duel thread (each DLL_DuelSysAct) and the key
        /// thread both read the key; whichever sees a press first answers it.</summary>
        static void AdvisorPollKey()
        {
            bool pressed;
            lock (advisorKeyLock)
            {
                bool down = (AdvisorGetAsyncKeyState(AdvisorToggleKey) & 0x8000) != 0;
                bool front = AdvisorIsForeground();
                // The game window must be in front before the press as well: F9 in the advice window closes that window
                // itself and hands the focus back to the game while the key is still down.
                pressed = down && !advisorKeyDown && front && advisorKeyFront;
                advisorKeyDown = down;
                advisorKeyFront = front;
            }
            if (!pressed)
            {
                return;
            }
            lock (advisorLock)
            {
                if (!advisorInDuel)
                {
                    if (advisorEndedDuel.Length > 0)
                    {
                        AdvisorPost(AdvisorEvent("toggle", advisorEndedDuel), null);
                    }
                }
                else if (advisorState == AdvisorOff)
                {
                    AdvisorToast("LLM建議：旁觀與重播不提供建議");
                }
                else
                {
                    advisorLinked = true;
                    if (advisorBoard != null)
                    {
                        advisorDirty = true;
                    }
                    advisorNextSend = DateTime.MinValue;
                    AdvisorPost(AdvisorEvent("toggle"), null);
                }
            }
        }

        /// <summary>Key thread, from the first duel on: reads F9 also where DLL_DuelSysAct does not run, such as after a
        /// duel. Nothing may leave this thread: an exception that ends it would end the game.</summary>
        static void AdvisorWatchKeys()
        {
            while (true)
            {
                try
                {
                    Thread.Sleep(AdvisorKeyPollMs);
                    AdvisorPollKey();
                }
                catch (Exception e)
                {
                    if (!advisorKeyFailed)
                    {
                        advisorKeyFailed = true;
                        try
                        {
                            Log("[LLM] advisor keys: " + e.Message);
                        }
                        catch
                        {
                        }
                    }
                }
            }
        }

        static bool AdvisorIsForeground()
        {
            uint processId;
            AdvisorGetWindowThreadProcessId(AdvisorGetForegroundWindow(), out processId);
            return processId == (uint)AdvisorProcessId();
        }

        static int AdvisorProcessId()
        {
            if (advisorProcessId == 0)
            {
                advisorProcessId = System.Diagnostics.Process.GetCurrentProcess().Id;
            }
            return advisorProcessId;
        }

        static void AdvisorToast(string message)
        {
            TradeUtils.AddAction(() =>
            {
                try
                {
                    YgomGame.Menu.ToastMessageInform.Open(message);
                }
                catch
                {
                }
            });
        }

        /// <summary>
        /// One background thread that writes the advisor messages, in order, to the pipe YGO-LAN.exe opens for this
        /// Windows user (one JSON line per connection, answered with one line). A newer snapshot replaces a queued one.
        /// While the launcher cannot be reached, messages wait and the oldest go first when more than MaxQueue pile up;
        /// toggles do not wait: every one in the queue is dropped with one notice, so a press of F9 never opens or
        /// closes the window later, when the launcher is back. A press also ends the wait before the next try.
        /// </summary>
        static class AdvisorSender
        {
            const int MaxQueue = 64, ConnectMs = 500, ReplyMs = 3000, RetryMs = 3000;
            const int MaxReplyBytes = 1 << 16;

            sealed class Item
            {
                public bool Snapshot, Toggle;
                public string Line;
            }

            static readonly object gate = new object();
            static readonly LinkedList<Item> queue = new LinkedList<Item>();
            static Thread thread;
            static bool unreachable;
            // The pipe was last found in the hands of another account's process (said once in the log).
            static bool foreign;

            static string PipeName
            {
                get { return "YGO-LAN-LLM-" + WindowsIdentity.GetCurrent().User.Value; }
            }

            public static void Enqueue(Dictionary<string, object> message, bool snapshot)
            {
                var item = new Item
                {
                    Snapshot = snapshot,
                    Toggle = !snapshot && (message["event"] as string) == "toggle",
                    Line = MiniJSON.Json.Serialize(message)
                };
                lock (gate)
                {
                    if (snapshot && queue.Count > 0 && queue.Last.Value.Snapshot)
                    {
                        queue.RemoveLast();
                    }
                    queue.AddLast(item);
                    while (queue.Count > MaxQueue)
                    {
                        queue.RemoveFirst();
                    }
                    if (thread == null)
                    {
                        thread = new Thread(Run) { IsBackground = true, Name = "LLM advisor" };
                        thread.Start();
                    }
                    Monitor.Pulse(gate);
                }
            }

            static void Run()
            {
                while (true)
                {
                    Item item;
                    lock (gate)
                    {
                        while (queue.Count == 0)
                        {
                            Monitor.Wait(gate);
                        }
                        item = queue.First.Value;
                    }
                    bool sent = false;
                    try
                    {
                        sent = Write(item.Line);
                    }
                    catch (Exception e)
                    {
                        Log("[LLM] advisor pipe: " + e.Message);
                    }
                    bool dropped = false;
                    lock (gate)
                    {
                        if (sent)
                        {
                            if (queue.Count > 0 && queue.First.Value == item)
                            {
                                queue.RemoveFirst();
                            }
                        }
                        else
                        {
                            for (LinkedListNode<Item> node = queue.First; node != null;)
                            {
                                LinkedListNode<Item> next = node.Next;
                                if (node.Value.Toggle)
                                {
                                    queue.Remove(node);
                                    dropped = true;
                                }
                                node = next;
                            }
                            // With the toggles gone, a board that a newer board now follows directly is stale.
                            for (LinkedListNode<Item> node = queue.First; node != null;)
                            {
                                LinkedListNode<Item> next = node.Next;
                                if (node.Value.Snapshot && next != null && next.Value.Snapshot)
                                {
                                    queue.Remove(node);
                                }
                                node = next;
                            }
                        }
                    }
                    if (dropped)
                    {
                        AdvisorToast("LLM建議：找不到YGO-LAN啟動器，請保持啟動器開啟後再按F9");
                    }
                    if (sent != !unreachable)
                    {
                        unreachable = !sent;
                        Log("[LLM] advisor: launcher " + (sent ? "reached" : "not reachable"));
                    }
                    if (!sent)
                    {
                        // Up to RetryMs, or until a press of F9 waits for its notice. Other messages do not end the
                        // wait: a duel played with the launcher closed would otherwise try the pipe at every board.
                        lock (gate)
                        {
                            DateTime until = DateTime.UtcNow.AddMilliseconds(RetryMs);
                            int left;
                            while (!HasToggle() && (left = (int)(until - DateTime.UtcNow).TotalMilliseconds) > 0)
                            {
                                Monitor.Wait(gate, left);
                            }
                        }
                    }
                }
            }

            /// <summary>Inside gate: a press of F9 is waiting.</summary>
            static bool HasToggle()
            {
                foreach (Item queued in queue)
                {
                    if (queued.Toggle)
                    {
                        return true;
                    }
                }
                return false;
            }

            /// <summary>True when the launcher took the line (its answer is only logged when it is an error); false when
            /// no launcher listens, the pipe's server is not a process of this Windows account, or the line was not
            /// taken in time.</summary>
            static bool Write(string message)
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    try
                    {
                        pipe.Connect(ConnectMs);
                    }
                    catch (TimeoutException)
                    {
                        return false;
                    }
                    catch (IOException)
                    {
                        return false;
                    }
                    // Before the first byte: the board holds the seat's hand, set cards and deck.
                    if (!AgentPipe.ServedBy(pipe, WindowsIdentity.GetCurrent().User))
                    {
                        if (!foreign)
                        {
                            foreign = true;
                            Log("[LLM] advisor: the pipe is not served by a process of this Windows account; nothing is sent to it");
                        }
                        return false;
                    }
                    foreign = false;
                    DateTime deadline = DateTime.UtcNow.AddMilliseconds(ReplyMs);
                    byte[] data = Encoding.UTF8.GetBytes(message + "\n");
                    IAsyncResult write = pipe.BeginWrite(data, 0, data.Length, null, null);
                    if (!Finish(write, deadline))
                    {
                        // Not taken: the line stays queued and goes out again (leaving the using block cancels this
                        // write). Should the launcher have read all of it after all, the second copy changes nothing:
                        // a board or a begin of the duel it follows and an end of a duel already ended are no-ops there.
                        Log("[LLM] advisor: the launcher did not take the message in time");
                        return false;
                    }
                    pipe.EndWrite(write);
                    string reply = ReadLine(pipe, deadline);
                    var response = reply == null ? null : MiniJSON.Json.Deserialize(reply) as Dictionary<string, object>;
                    object ok;
                    if (response == null || !response.TryGetValue("ok", out ok) || !(ok is bool) || !(bool)ok)
                    {
                        Log("[LLM] advisor: the launcher answered " + (reply ?? "nothing"));
                    }
                    return true;
                }
            }

            /// <summary>Waits for an asynchronous pipe operation until the deadline. False while it is still pending:
            /// disposing the pipe then cancels it.</summary>
            static bool Finish(IAsyncResult io, DateTime deadline)
            {
                int wait = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                return io.IsCompleted || io.AsyncWaitHandle.WaitOne(wait);
            }

            static string ReadLine(PipeStream pipe, DateTime deadline)
            {
                var line = new MemoryStream();
                var chunk = new byte[4096];
                while (true)
                {
                    IAsyncResult read = pipe.BeginRead(chunk, 0, chunk.Length, null, null);
                    if (!Finish(read, deadline))
                    {
                        return null;
                    }
                    int n = pipe.EndRead(read);
                    if (n <= 0)
                    {
                        break;
                    }
                    int end = Array.IndexOf(chunk, (byte)'\n', 0, n);
                    line.Write(chunk, 0, end < 0 ? n : end);
                    if (end >= 0)
                    {
                        break;
                    }
                    if (line.Length > MaxReplyBytes)
                    {
                        return null;
                    }
                }
                return line.Length == 0 ? null : Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
            }
        }
    }
}
