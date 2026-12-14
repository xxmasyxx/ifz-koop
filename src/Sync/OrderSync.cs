using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Gameplay.Units;
using Gameplay.Units.Orders;
using Gameplay.Units.Player;
using HarmonyLib;
using IfzCoop.Game;
using IfzCoop.Net;
using Newtonsoft.Json;
using Serialization.Data.Orders;
using Steamworks;
using GameJson = Utilities.JsonSerializer;

namespace IfzCoop.Sync
{
    /// <summary>
    /// Trupp-Befehle aller Spieler wirken bei allen.
    ///
    /// Abgefangen wird OrdersHandlers.GiveOrder, aber nur, wenn der Aufruf von einer Spielereingabe kommt
    /// (Klick auf Karte, Gebäude, Gegner, Fahrzeug, Trupp-Panel …). Befehle, die das Spiel selbst vergibt
    /// (Ereignisse, Flucht, Laden), laufen auf jedem Rechner von allein und werden nicht verschickt.
    ///
    /// Der Befehl wird mit dem Speicherformat des Spiels übertragen (Order.GetSerializedData → JSON) und
    /// beim Empfänger so ausgeführt, wie das Spiel gespeicherte Befehle lädt (OrdersLoader).
    /// Der Absender führt seinen Befehl sofort selbst aus; der Host verteilt Gast-Befehle an alle anderen.
    /// </summary>
    internal sealed class OrderSync
    {
        // Klassen, aus denen Spielereingaben kommen (Aufrufer von GiveOrder im Spielcode).
        private static readonly HashSet<string> InputTypes = new HashSet<string>
        {
            "SquadsController", "SquadWeaponCursor", "EnemyMouseEventsHandler", "SwarmClickHandler",
            "VirtualGroup", "AreaScavengeCursor", "Vehicle", "SquadLabel", "SquadPanelInfo",
        };

        // Klassen, die selbst Befehle vergeben; liegt eine davon im Aufrufstapel, ist es keine Eingabe.
        private static readonly HashSet<string> GameLogicTypes = new HashSet<string>
        {
            "EventsSystemController", "GroupBuilder", "OrdersLoader", "RunAwayFromEnterableHandler",
            "GameConsoleCommandHandler", "ExchangeStarter",
        };

        private static readonly AccessTools.FieldRef<OrdersHandlers, Group> GroupField =
            AccessTools.FieldRefAccess<OrdersHandlers, Group>("_group");

        private readonly Session _session;
        private bool _applyingRemote;

        public int Sent { get; private set; }
        public int Received { get; private set; }

        public OrderSync(Session session)
        {
            _session = session;
        }

        private bool Active =>
            (_session.Role == Role.Host && _session.ActiveGuestCount > 0) || _session.GuestControlsLocked;

        /// <summary>Prefix von OrdersHandlers.GiveOrder.</summary>
        public void OnGiveOrder(OrdersHandlers handlers, Order order, bool clearOrders, bool overrideClearByShifting, bool checkLoop, bool clearRelatedData)
        {
            if (_applyingRemote || !Active || order == null)
                return;

            var group = GroupField(handlers);
            if (group == null || !IsPlayerSquad(group) || !CameFromPlayerInput(out bool viaExchange))
                return;
            // Zusatz (ab 0.27.22): 1 = Anmarsch zum Tauschen, 2 = Granatenwurf. Das Speicherformat des Spiels kennt beides nicht.
            byte extra = ExtraNone;
            if (viaExchange)
                extra = ExtraExchange;
            else if (order is AttackOnGroundOrder ground && GrenadeField != null && GrenadeField.GetValue(ground) != null)
                extra = ExtraGrenade;

            // Shift (Befehl anhängen) beim Absender auflösen, wie GiveOrder es gleich selbst tut.
            bool effectiveClear = clearOrders;
            if (clearOrders && overrideClearByShifting)
                effectiveClear = !IsShiftPressed(handlers);

            string json;
            try
            {
                var data = order.GetSerializedData();
                if (data == null)
                    return;
                json = JsonConvert.SerializeObject(data, typeof(OrderSerializedData), GameJson.DefaultSettings);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Befehl {order.GetType().Name} lässt sich nicht übertragen: {e.Message}");
                return;
            }

            var message = Build(group.Id, json, effectiveClear, checkLoop, clearRelatedData, extra);
            if (_session.Role == Role.Host)
                _session.BroadcastToGuests(message);
            else
                _session.SendToHost(message);
            _session.SquadViews?.NoteOrder(group.Id, _session.MyId.m_SteamID);
            Sent++;
            Plugin.Log.LogInfo($"IFZCOOP order out: {order.GetType().Name} -> {group.Id}");
        }

        // ------------------------------------------------- Gast: Anmarsch zum Tauschen

        private sealed class Approach
        {
            public Controllers.Exchange.ExchangeStarter Starter;
            public float Until;
            public UnityEngine.Vector3 LastPos;
            public float StillSince;
        }

        private readonly List<Approach> _approaches = new List<Approach>();
        private bool _nearBefore;
        private static readonly System.Reflection.MethodInfo MoveCompleteMethod =
            AccessTools.Method(typeof(Controllers.Exchange.ExchangeStarter), "HandleMoveOrderComplete");
        private const float ApproachTimeout = 300f;

        public int ApproachesDone { get; private set; }

        /// <summary>Prefix ExchangeStarter.MoveSquadToAimIfNeed.</summary>
        public void GuestExchangeMoveBefore(Controllers.Exchange.ExchangeStarter starter)
        {
            _nearBefore = true;
            if (_session.Role != Role.Guest || !_session.GuestControlsLocked)
                return;
            try { _nearBefore = starter.CheckIsNearAim(); } catch { }
        }

        /// <summary>
        /// Postfix ExchangeStarter.MoveSquadToAimIfNeed. Der Trupp des Gastes ist eine Puppe: sein Anmarsch-Befehl wird hier nie
        /// „fertig“. Deshalb merken und selbst prüfen, wann der Trupp (vom Host bewegt) angekommen ist.
        /// </summary>
        public void GuestExchangeMoveAfter(Controllers.Exchange.ExchangeStarter starter)
        {
            if (_nearBefore || starter == null || _session.Role != Role.Guest || !_session.GuestControlsLocked)
                return;
            _approaches.RemoveAll(a => ReferenceEquals(a.Starter, starter) || ReferenceEquals(a.Starter.SquadInExchange, starter.SquadInExchange));
            var g = starter.SquadInExchange;
            _approaches.Add(new Approach
            {
                Starter = starter,
                Until = UnityEngine.Time.realtimeSinceStartup + ApproachTimeout,
                LastPos = g != null ? g.transform.position : default,
                StillSince = UnityEngine.Time.realtimeSinceStartup,
            });
            Plugin.Log.LogInfo($"IFZCOOP exchange approach {g?.Id} ({starter.GetType().Name})");
        }

        /// <summary>Postfix ExchangeStarter.HandleMoveOrderFailed: abgebrochen (neuer Befehl, Ziel weg).</summary>
        public void GuestExchangeMoveFailed(Controllers.Exchange.ExchangeStarter starter)
        {
            _approaches.RemoveAll(a => ReferenceEquals(a.Starter, starter));
        }

        public void GuestFrame()
        {
            if (_approaches.Count == 0)
                return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            for (int i = _approaches.Count - 1; i >= 0; i--)
            {
                var a = _approaches[i];
                var g = a.Starter.SquadInExchange;
                if (g == null || now > a.Until)
                {
                    _approaches.RemoveAt(i);
                    if (g != null)
                    {
                        try { a.Starter.HandleMoveOrderFailed(); }
                        catch (Exception e) { Plugin.Log.LogDebug("Tausch-Anmarsch abbrechen: " + e.Message); }
                    }
                    continue;
                }
                var pos = g.transform.position;
                if ((pos - a.LastPos).sqrMagnitude > 0.0001f)
                {
                    a.LastPos = pos;
                    a.StillSince = now;
                }
                bool near = false;
                try { near = IsNear(a, now); }
                catch (Exception e) { Plugin.Log.LogDebug("Tausch-Anmarsch prüfen: " + e.Message); }
                if (!near)
                    continue;
                _approaches.RemoveAt(i);
                try
                {
                    MoveCompleteMethod?.Invoke(a.Starter, null);
                    ApproachesDone++;
                    Plugin.Log.LogInfo($"IFZCOOP exchange approach done {g.Id}");
                }
                catch (Exception e) { Plugin.Log.LogWarning($"Tausch-Anmarsch {g.Id}: {e.InnerException?.Message ?? e.Message}"); }
            }
        }

        private static bool IsNear(Approach a, float now)
        {
            var st = a.Starter;
            if (st.CheckIsNearAim())
                return true;
            // Mit Fahrzeug fragt das Spiel „Ziel erreicht“ der eigenen Wegsuche – die läuft bei der Puppe nicht.
            // Ersatz: der Trupp steht seit einer Sekunde still und ist so nah, wie das Spiel es verlangt.
            var g = st.SquadInExchange;
            if (!g.VehicleHandler.HaveVehicle() || now - a.StillSince < 1f)
                return false;
            UnityEngine.Transform target = null;
            if (st is Controllers.Exchange.ExchangeWithBuildingStarter b) target = b.Building != null ? b.Building.transform : null;
            else if (st is Controllers.Exchange.ExchangeWithConvoyStructureStarter c) target = c.ConvoyStructure != null ? c.ConvoyStructure.transform : null;
            return target != null && UnityEngine.Vector3.Distance(g.transform.position, target.position) < 1.5f;
        }

        public void Reset()
        {
            _approaches.Clear();
        }

        public void HostOnOrder(Peer from, BinaryReader r)
        {
            var o = Read(r);
            if (Apply(o, from.Name))
            {
                _session.SquadViews?.NoteOrder(o.GroupId, from.Id.m_SteamID);
                _session.BroadcastToGuests(Build(o.GroupId, o.Json, o.Clear, o.CheckLoop, o.ClearRelated, o.Extra), except: from.Id);
            }
        }

        public void GuestOnOrder(BinaryReader r)
        {
            Apply(Read(r), "Host");
        }

        private bool Apply(Incoming o, string who)
        {
            var group = FindSquad(o.GroupId);
            if (group == null || group.OrdersHandlers == null)
            {
                Plugin.Log.LogWarning($"Befehl von {who} für Trupp {o.GroupId} verworfen: Trupp gibt es hier nicht");
                return false;
            }

            Order order;
            try
            {
                var data = JsonConvert.DeserializeObject<OrderSerializedData>(o.Json, GameJson.DefaultSettings);
                GameAccess.GameContainer?.Inject(data);
                order = data?.DeserializeOrder();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Befehl von {who} nicht lesbar: {e.Message}");
                return false;
            }
            if (order == null)
            {
                Plugin.Log.LogWarning($"Befehl von {who} für {o.GroupId}: Ziel gibt es hier nicht");
                return false;
            }
            try { order = WithExtra(group, order, o.Extra); }
            catch (Exception e) { Plugin.Log.LogWarning($"Befehl von {who} für {o.GroupId}, Zusatz {o.Extra}: {e.Message}"); }

            // Wie ExchangeStarter.MoveSquadToAimIfNeed: „Ziel erreicht“ vom letzten Weg löschen – sonst gilt der Anmarsch
            // mit Fahrzeug sofort als fertig und der Trupp fährt gar nicht erst los.
            if (o.Extra == ExtraExchange)
            {
                try { group.Movement.ClearReachedDestination(); }
                catch (Exception e) { Plugin.Log.LogDebug("Tausch-Anmarsch vorbereiten: " + e.Message); }
            }

            _applyingRemote = true;
            try
            {
                group.OrdersHandlers.GiveOrder(order, o.Clear, overrideClearByShifting: false, checkLoop: o.CheckLoop, clearRelatedData: o.ClearRelated);
            }
            finally
            {
                _applyingRemote = false;
            }
            Received++;
            Plugin.Log.LogInfo($"IFZCOOP order in: {order.GetType().Name} -> {o.GroupId} (von {who})");
            return true;
        }

        // ------------------------------------------------------------- Hilfen

        private sealed class Incoming
        {
            public string GroupId;
            public string Json;
            public bool Clear;
            public bool CheckLoop;
            public bool ClearRelated;
            public byte Extra;
        }

        private const byte ExtraNone = 0, ExtraExchange = 1, ExtraGrenade = 2;

        private static readonly System.Reflection.FieldInfo GrenadeField =
            AccessTools.Field(typeof(AttackOnGroundOrder), "_attackableAccessoryResource");

        /// <summary>
        /// Baut den Befehl so nach, wie ihn das Spiel beim Absender angelegt hat. Das Speicherformat verliert
        /// „nur hingehen, nicht durchsuchen“ (Tauschen) und die Granate.
        /// </summary>
        private static Order WithExtra(Group group, Order order, byte extra)
        {
            if (extra == ExtraExchange)
            {
                if (order is MoveToBuildingOrder mb)
                {
                    var n = new MoveToBuildingOrder(mb.Building, endWithoutScavenging: true, isForExchange: true);
                    if (mb.MoveToPosition.HasValue) n.MoveToPosition = mb.MoveToPosition;
                    return n;
                }
                if (order is MoveToExpeditionTileOrder mt)
                    return new MoveToExpeditionTileOrder(mt.Tile, endWithoutScavenging: true);
                if (order is MoveToConvoyStructureOrder mc)
                    return new MoveToConvoyStructureOrder(mc.ConvoyStructure, isForExchange: true);
                if (order is FollowOrder f && f.GroupToFollow != null)
                {
                    bool vehicle = group.VehicleHandler.HaveVehicle() || f.GroupToFollow.VehicleHandler.HaveVehicle();
                    return new FollowOrder(f.GroupToFollow, vehicle ? 2.5f : 1f);
                }
            }
            else if (extra == ExtraGrenade && order is AttackOnGroundOrder g)
            {
                if (group.AccessoryHandler != null
                    && group.AccessoryHandler.TryGetAccessoryResource(Gameplay.GameResources.ResourceID.res_grenades, out var res)
                    && res is Gameplay.Units.Equipment.AccessoryResources.AttackableAccessoryResource grenade)
                    return new AttackOnGroundOrder(new AttackOnGroundInfo(g.AttackPoint, grenade));
            }
            return order;
        }

        private static byte[] Build(string groupId, string json, bool clear, bool checkLoop, bool clearRelated, byte extra)
        {
            return Protocol.Build(Msg.SquadOrder, w =>
            {
                w.Write(groupId);
                w.Write(json);
                w.Write(clear);
                w.Write(checkLoop);
                w.Write(clearRelated);
                w.Write(extra); // Anhang ab 0.27.22, ältere Versionen lesen ihn nicht
            });
        }

        private static Incoming Read(BinaryReader r)
        {
            var o = new Incoming
            {
                GroupId = r.ReadString(),
                Json = r.ReadString(),
                Clear = r.ReadBoolean(),
                CheckLoop = r.ReadBoolean(),
                ClearRelated = r.ReadBoolean(),
            };
            if (r.BaseStream.Position < r.BaseStream.Length)
                o.Extra = r.ReadByte();
            return o;
        }

        private static Group FindSquad(string id)
        {
            var squads = GameAccess.Game<SquadsController>()?.Squads;
            if (squads == null)
                return null;
            for (int i = 0; i < squads.Count; i++)
                if (squads[i] != null && squads[i].Id == id)
                    return squads[i];
            return null;
        }

        private static bool IsPlayerSquad(Group group)
        {
            var squads = GameAccess.Game<SquadsController>()?.Squads;
            if (squads == null)
                return false;
            for (int i = 0; i < squads.Count; i++)
                if (ReferenceEquals(squads[i], group))
                    return true;
            return false;
        }

        /// <param name="viaExchange">Gast: der Befehl ist der Anmarsch zum Tauschen (ExchangeStarter). Beim Host läuft der
        /// Anmarsch von selbst; beim Gast führt die Puppe nichts aus, also muss er an den Host (bis 0.27.21 ging er verloren:
        /// Tauschen mit einem entfernten Ziel tat beim Gast nichts).</param>
        private bool CameFromPlayerInput(out bool viaExchange)
        {
            viaExchange = false;
            bool input = false;
            var frames = new StackTrace(2, false).GetFrames();
            if (frames == null)
                return false;
            foreach (var frame in frames)
            {
                var type = frame.GetMethod()?.DeclaringType;
                // Lambdas und Iteratoren stecken in verschachtelten Compiler-Klassen.
                while (type != null && type.IsNested && type.Name.StartsWith("<", StringComparison.Ordinal))
                    type = type.DeclaringType;
                if (type == null)
                    continue;
                if (type.Name == "ExchangeStarter" && _session.Role == Role.Guest)
                {
                    viaExchange = true;
                    return true;
                }
                if (GameLogicTypes.Contains(type.Name))
                    return false;
                if (InputTypes.Contains(type.Name))
                    input = true;
            }
            return input;
        }

        // GameKeysController.IsShifPressed (so heißt es im Spiel) kommt aus einer Basisklasse; per Traverse
        // gelesen, damit es egal ist, ob es Feld oder Eigenschaft ist.
        private static bool IsShiftPressed(OrdersHandlers handlers)
        {
            try
            {
                var keys = Traverse.Create(handlers).Field("_gameKeysController");
                if (keys.GetValue() == null)
                    return false;
                var prop = keys.Property("IsShifPressed");
                if (prop.PropertyExists())
                    return prop.GetValue<bool>();
                var field = keys.Field("IsShifPressed");
                return field.FieldExists() && field.GetValue<bool>();
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
