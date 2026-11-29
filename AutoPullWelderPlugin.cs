using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HarmonyLib;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.Permissions;
using Keen.Game2.Simulation.GameSystems.Player;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Plugins;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Utils;

namespace AutoPullWelderSE2
{
    public class Plugin : IPlugin
    {
        public static Plugin Instance { get; private set; }
        private static readonly string LogPath = ResolveLogPath();
        private static readonly HashSet<string> LoggedOnceKeys = new();

        private static string ResolveLogPath()
        {
            try
            {
                string appData = Singleton<VRageCore>.Instance?.AppDataPath;
                if (!string.IsNullOrWhiteSpace(appData))
                {
                    Directory.CreateDirectory(appData);
                    return Path.Combine(appData, "AutoPullWelderSE2.log");
                }
            }
            catch { }

            string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Plugins");
            try { Directory.CreateDirectory(fallback); } catch { }
            return Path.Combine(fallback, "AutoPullWelderSE2.log");
        }

        public Plugin()
        {
            Instance = this;
            Log("=== AutoPullWelderSE2 starting ===");

            try
            {
                var harmony = new Harmony("com.rjohn.se2.autopullwelder");
                foreach (Type type in Assembly.GetExecutingAssembly().GetTypes())
                {
                    if (type.GetCustomAttributes<HarmonyPatch>().Any())
                    {
                        try
                        {
                            harmony.CreateClassProcessor(type).Patch();
                            Log($"Patched {type.Name} successfully.");
                        }
                        catch (Exception ex)
                        {
                            Log($"Failed to patch {type.Name}: {ex}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"Fatal init error: {ex}");
            }
        }

        public static void Log(string message)
        {
            try { File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}"); } catch { }
        }

        public static void LogOnce(string key, string message)
        {
            lock (LoggedOnceKeys) { if (!LoggedOnceKeys.Add(key)) return; }
            Log(message);
        }
    }
        internal static class Se2SessionHelper
    {
        public static ClientPlayersSessionComponent ClientPlayers;
        public static PermissionsSessionComponent GetPermissions()
        {
            var cpEntity = ClientPlayers?.Entity;
            if (cpEntity == null) return null;
            foreach (var comp in cpEntity.Components)
            {
                if (comp is PermissionsSessionComponent p)
                    return p;
            }
            return null;
        }

        private static readonly FieldInfo ToolGameModeField =
            AccessTools.Field(typeof(IntegrityToolComponent), "_gameMode");

        private static readonly FieldInfo ControllerControlledField =
            typeof(PlayerControllerComponent).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(f => f.FieldType == typeof(Entity));

        private static readonly PropertyInfo ToolInventoryProp =
            AccessTools.Property(typeof(IntegrityToolComponent), "Inventory");

        private static readonly PropertyInfo ToolCurrentModeProp =
            AccessTools.Property(typeof(IntegrityToolComponent), "CurrentMode");

        private static readonly MethodInfo PermGetOwnerMethod =
            AccessTools.Method(typeof(PermissionsSessionComponent), "GetOwner", new[] { typeof(Entity) });

        private static readonly MethodInfo PermHasOwnerAccessMethod =
            AccessTools.Method(typeof(PermissionsSessionComponent), "HasOwnerAccess", new[] { typeof(IdentityId?), typeof(IdentityId) });

        private static readonly MethodInfo PermIsFriendlyMethod =
            AccessTools.Method(typeof(PermissionsSessionComponent), "IsFriendly", new[] { typeof(IdentityId), typeof(Entity) });

        public static InventoryComponent GetToolInventory(IntegrityToolComponent tool) =>
            ToolInventoryProp?.GetValue(tool) as InventoryComponent;

        public static bool TryGetLocalPlayer(out IdentityId identity, out Entity controlledEntity)
        {
            identity = default;
            controlledEntity = null;
            var cp = ClientPlayers;
            if (cp == null) return false;

            identity = cp.LocalPlayerIdentity;
            var controller = cp.LocalPlayerController;
            if (controller != null && ControllerControlledField != null)
            {
                controlledEntity = ControllerControlledField.GetValue(controller) as Entity;
            }
            return true;
        }

        public static bool IsLocalCharacterEntity(Entity entity, IdentityId localIdentity, Entity controlledEntity)
        {
            if (entity == null) return false;
            if (controlledEntity != null)
                return entity == controlledEntity;

            bool isCharacter = false;
            OwnershipComponent ownership = null;
            foreach (var comp in entity.Components)
            {
                if (comp is CharacterComponent) isCharacter = true;
                else if (comp is OwnershipComponent own) ownership = own;
            }

            return isCharacter && ownership != null && ownership.Owner.Equals(localIdentity);
        }

        public static bool IsCreativeOrRawMode(IntegrityToolComponent tool, IdentityId localIdentity, Entity playerEntity)
        {
            if (tool != null && ToolCurrentModeProp?.GetValue(tool) is IntegrityToolComponent.IntegrityToolMode mode && mode == IntegrityToolComponent.IntegrityToolMode.Raw)
                return true;

            var gameMode = ToolGameModeField?.GetValue(tool) as IGameMode;
            if (gameMode != null)
            {
                if (playerEntity != null && gameMode.IsCreative(playerEntity))
                    return true;
                if (gameMode.IsCreative(localIdentity))
                    return true;
            }

            return false;
        }

        public static bool HasContainerAccess(Entity containerEntity, IdentityId localIdentity)
        {
            if (containerEntity == null || containerEntity.Scene == null) return false;

            try
            {
                string debugName = containerEntity.DebugName ?? string.Empty;
                if (debugName.IndexOf("Delivery", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    debugName.IndexOf("Contract", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    debugName.IndexOf("NPC", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }

                var permissions = GetPermissions();
                if (permissions == null)
                    return true;

                var owner = PermGetOwnerMethod?.Invoke(permissions, new object[] { containerEntity }) as IdentityId?;
                if (!owner.HasValue)
                    return true;

                bool hasOwner = PermHasOwnerAccessMethod?.Invoke(permissions, new object[] { owner, localIdentity }) is bool b1 && b1;
                bool isFriend = PermIsFriendlyMethod?.Invoke(permissions, new object[] { localIdentity, containerEntity }) is bool b2 && b2;
                return hasOwner || isFriend;
            }
            catch
            {
                return false;
            }
        }
    }

    [HarmonyPatch(typeof(ClientPlayersSessionComponent), "Init")]
    public static class ClientPlayersInitPatch
    {
        static void Postfix(ClientPlayersSessionComponent __instance)
        {
            Se2SessionHelper.ClientPlayers = __instance;
            Plugin.Log("ClientPlayersSessionComponent initialized.");
        }
    }

    

 [HarmonyPatch]
    public static class InventoryRegistryPatch
    {
        private static readonly HashSet<InventoryComponent> ActiveInventories = new();
        private static readonly object Sync = new();

        private static IEnumerable<MethodBase> TargetMethods()
        {
            var names = new[] { "OnAddedToScene", "OnAddedToWorld", "Init", "Deserialize", "OnLoaded" };
            foreach (var name in names)
            {
                foreach (var m in typeof(InventoryComponent).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.Name == name && !m.IsAbstract && !m.ContainsGenericParameters)
                        yield return m;
                }
            }
        }

        static void Postfix(InventoryComponent __instance)
        {
            Register(__instance);
        }

        public static void Register(InventoryComponent inv)
        {
            if (inv == null) return;
            lock (Sync)
            {
                ActiveInventories.Add(inv);
                foreach (var rel in inv.GetAllRelatedInventories())
                {
                    if (rel != null) ActiveInventories.Add(rel);
                }
            }
        }

        private static List<InventoryComponent> _cachedList = new();
        private static long _lastCacheTickMs;

        public static void InvalidateCache() { _lastCacheTickMs = 0; } public static List<InventoryComponent> GetSnapshot()
        {
            long now = Environment.TickCount64;
            if (now - _lastCacheTickMs < 500 && _cachedList.Count > 0)
                return _cachedList;

            lock (Sync)
            {
                _lastCacheTickMs = now;
                ActiveInventories.RemoveWhere(i => i == null || i.Entity == null || i.Entity.Scene == null);
                _cachedList = ActiveInventories.ToList();
                return _cachedList;
            }
        }
    }

    [HarmonyPatch(typeof(IntegrityToolComponent), "TryMaterializeBlock")]
    public static class TryMaterializeBlockPatch
    {
        static void Prefix(IntegrityToolComponent __instance)
        {
            try
            {
                if (__instance == null) return;
                var playerInventory = Se2SessionHelper.GetToolInventory(__instance);
                if (playerInventory == null) return;

                Entity toolOwner = playerInventory.Entity ?? __instance.Entity;
                if (toolOwner == null || toolOwner.Scene == null) return;

                if (!Se2SessionHelper.TryGetLocalPlayer(out IdentityId localIdentity, out Entity controlledEntity))
                    return;
                if (!Se2SessionHelper.IsLocalCharacterEntity(toolOwner, localIdentity, controlledEntity))
                    return;
                if (Se2SessionHelper.IsCreativeOrRawMode(__instance, localIdentity, toolOwner))
                    return;

                foreach (var invItem in InventoryRegistryPatch.GetSnapshot())
                {
                    if (invItem == null || invItem == playerInventory) continue;
                    try
                    {
                        Entity ent = invItem.Entity;
                        if (ent == null || ent.Scene == null || ent == toolOwner) continue;
                        if (!Se2SessionHelper.HasContainerAccess(ent, localIdentity)) continue;

                        var items = invItem.Items;
                        for (int i = 0; i < items.Length; i++)
                        {
                            if (items[i].Amount <= FixedPoint.Zero) continue;
                            var def = invItem.GetItemDefinition(i);
                            if (def == null) continue;

                            string name = def.ToString() ?? string.Empty;
                            if (name.IndexOf("SteelPlate", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                if (playerInventory.CountItem(def) < (FixedPoint)1)
                                {
                                    invItem.TransferByDef(playerInventory, def, 0, (FixedPoint)1, true);
                                    return;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("TryMaterializeBlockPrefix", $"Error in TryMaterializeBlock Prefix: {ex.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(IntegrityToolComponent), "SecureItemForWeld")]
    public static class SecureItemForWeldPatch
    {
        static void Prefix(
            IntegrityToolComponent __instance,
            CubeBlockComponent block,
            CubeBlockDefinition blockType,
            float currentBuildProgress,
            Span<ItemDefinition> reservedItems,
            ItemDefinition requiredItem)
        {
            try
            {
                if (__instance == null || blockType == null || requiredItem == null)
                    return;

                var playerInventory = Se2SessionHelper.GetToolInventory(__instance);
                if (playerInventory == null)
                    return;

                Entity toolOwner = playerInventory.Entity ?? __instance.Entity;
                if (toolOwner == null || toolOwner.Scene == null)
                    return;

                if (!Se2SessionHelper.TryGetLocalPlayer(out IdentityId localIdentity, out Entity controlledEntity))
                    return;

                if (!Se2SessionHelper.IsLocalCharacterEntity(toolOwner, localIdentity, controlledEntity))
                    return;

                if (Se2SessionHelper.IsCreativeOrRawMode(__instance, localIdentity, toolOwner))
                    return;

                int reservedTypeCount = 0;
                for (int i = 0; i < reservedItems.Length; i++)
                {
                    if (reservedItems[i] == requiredItem)
                        reservedTypeCount++;
                }

                FixedPoint prepaid = block != null ? block.CountPrepaidItem(requiredItem) : (FixedPoint)0;
                FixedPoint availableNow = prepaid + playerInventory.CountItem(requiredItem);
                FixedPoint neededForCurrentStep = (FixedPoint)(reservedTypeCount + 1);

                if (availableNow >= neededForCurrentStep)
                    return;

                FixedPoint missingForStep = neededForCurrentStep - availableNow;
                PullFromAccessibleInventories(localIdentity, toolOwner, playerInventory, requiredItem, missingForStep);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("SecureItemForWeldPrefix", $"Error in SecureItemForWeld Prefix: {ex.Message}");
            }
        }

        private static void PullFromAccessibleInventories(
            IdentityId localIdentity,
            Entity playerEntity,
            InventoryComponent playerInventory,
            ItemDefinition itemDef,
            FixedPoint amountNeeded)
        {
            var checkedInventories = new HashSet<InventoryComponent>();
            FixedPoint remaining = amountNeeded;

            try
            {
                foreach (var related in playerInventory.GetAllRelatedInventories())
                {
                    if (TryPullFromSingleInventory(related, playerInventory, itemDef, ref remaining, checkedInventories))
                        return;
                }
            }
            catch { }

            foreach (var invItem in InventoryRegistryPatch.GetSnapshot())
            {
                if (invItem == null || invItem == playerInventory) continue;
                try
                {
                    Entity ent = invItem.Entity;
                    if (ent == null || ent.Scene == null || ent == playerEntity)
                        continue;

                    if (!Se2SessionHelper.HasContainerAccess(ent, localIdentity))
                        continue;

                    if (TryPullFromSingleInventory(invItem, playerInventory, itemDef, ref remaining, checkedInventories))
                        return;

                    foreach (var rel in invItem.GetAllRelatedInventories())
                    {
                        if (rel?.Entity != null && rel.Entity.Scene != null && Se2SessionHelper.HasContainerAccess(rel.Entity, localIdentity))
                        {
                            if (TryPullFromSingleInventory(rel, playerInventory, itemDef, ref remaining, checkedInventories))
                                return;
                        }
                    }
                }
                catch { }
            }
        }

        private static bool TryPullFromSingleInventory(
            InventoryComponent source,
            InventoryComponent targetPlayerInv,
            ItemDefinition itemDef,
            ref FixedPoint remaining,
            HashSet<InventoryComponent> visited)
        {
            if (source == null || source == targetPlayerInv || source.Entity == null || source.Entity.Scene == null || !visited.Add(source))
                return false;

            if (source.CountItem(itemDef) <= (FixedPoint)0)
                return false;

            FixedPoint moved = source.TransferByDef(targetPlayerInv, itemDef, 0, remaining, true);
            if (moved <= (FixedPoint)0)
            {
                moved = source.TransferByDef(targetPlayerInv, itemDef, null, remaining, true);
            }

            if (moved > (FixedPoint)0)
            {
                remaining -= moved;
            }

            return remaining <= FixedPoint.Zero;
        }
    }

       [HarmonyPatch]
    public static class BlueprintMaterialWindowPatch
    {
        private const BindingFlags AllFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        public static WeakReference<object> LastLifetime = new(null);

        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type detailType = AccessTools.TypeByName("Keen.Game2.Client.UI.Shared.UGC.Detail.DetailActions.DetailActionsControl");
            if (detailType != null)
            {
                foreach (var ctor in detailType.GetConstructors(AllFlags))
                    yield return ctor;
            }

            Type bpTabType = AccessTools.TypeByName("Keen.Game2.Client.UI.TerminalScreen.Blueprint.TerminalBlueprintsScreenViewModel");
            if (bpTabType != null)
            {
                foreach (var ctor in bpTabType.GetConstructors(AllFlags))
                    yield return ctor;
            }
        }
        private static object FindLifetimeInObject(object obj)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            while (t != null)
            {
                foreach (var f in t.GetFields(AllFlags))
                {
                    if (f.FieldType.IsPrimitive || f.FieldType == typeof(string) || f.FieldType.IsEnum)
                        continue;

                    if (f.Name.Equals("_toolbarInputHandler", StringComparison.OrdinalIgnoreCase) ||
                        f.Name.Contains("Lifetime", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = f.GetValue(obj);
                        if (val != null) return val;
                    }
                }
                t = t.BaseType;
            }
            return null;
        }

        private static void Postfix(object __instance)
        {
            try
            {
                if (__instance == null) return;

                var foundLifetime = FindLifetimeInObject(__instance);
                if (foundLifetime != null)
                    LastLifetime.SetTarget(foundLifetime);

                if (__instance is Control host)
                    new MaterialCheckCard(host);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("BlueprintWindowInit", $"BlueprintWindow init error: {ex.Message}");
            }
        }

        private static object GetMemberValue(object obj, string name)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            while (t != null)
            {
                try
                {
                    var prop = t.GetProperty(name, AllFlags);
                    if (prop != null && prop.GetIndexParameters().Length == 0)
                        return prop.GetValue(obj);

                    var field = t.GetField(name, AllFlags);
                    if (field != null)
                        return field.GetValue(obj);
                }
                catch { return null; }

                t = t.BaseType;
            }
            return null;
        }

        private sealed class MaterialCheckCard
        {
            private static readonly IBrush HeaderBrush = new SolidColorBrush(Color.FromRgb(135, 206, 235));
            private static readonly IBrush OkBrush = new SolidColorBrush(Color.FromRgb(120, 230, 140));
            private static readonly IBrush MissingBrush = new SolidColorBrush(Color.FromRgb(255, 115, 105));
            private static readonly IBrush InfoBrush = new SolidColorBrush(Color.FromRgb(190, 200, 210));

            private static bool IsRussian =>
                System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
                    .Equals("ru", StringComparison.OrdinalIgnoreCase) ||
                System.Globalization.CultureInfo.InstalledUICulture.TwoLetterISOLanguageName
                    .Equals("ru", StringComparison.OrdinalIgnoreCase);

            private readonly Control _host;
            private readonly Border _card;
            private readonly StackPanel _rows = new StackPanel { Spacing = 4.0, Margin = new Thickness(0, 0, 14, 0) };
            private readonly DispatcherTimer _timer;

            private Panel _targetPanel;
            private object _currentBlueprint;
            private object _activeTask;
            private static readonly Dictionary<string, (int blockCount, Dictionary<ItemDefinition, long> items)> BlueprintCache = new(StringComparer.OrdinalIgnoreCase);

            private static string GetBlueprintCacheKey(object bp, object model)
            {
                object id = GetMemberValue(bp, "Id") ?? GetMemberValue(model, "Id") ?? GetMemberValue(model, "WorkshopId");
                object name = GetMemberValue(bp, "Name") ?? GetMemberValue(bp, "Title") ?? GetMemberValue(model, "Name") ?? GetMemberValue(model, "Title");
                string key = $"{id}_{name}".Trim('_');
                return string.IsNullOrWhiteSpace(key) ? null : key;
            }

            public MaterialCheckCard(Control host)
            {
                _host = host;
                _card = new Border
                {
                    Width = 385.0,
                    MaxHeight = 482.0,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(455, 134, 0, 0),
                    Padding = new Thickness(12, 10, 8, 10),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1.2),
                    Background = new SolidColorBrush(Color.FromArgb(232, 16, 22, 28)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(215, 75, 130, 170)),
                    ZIndex = 999,
                    Child = new ScrollViewer { Content = _rows, MaxHeight = 430.0 },
                    IsVisible = false
                };

                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                _timer.Tick += (s, e) => SafeTick();

                _host.AttachedToVisualTree += (s, e) => Dispatcher.UIThread.Post(Attach);
                _host.DetachedFromVisualTree += (s, e) => Detach();
            }
            private void UpdateAdaptiveLayout(Control detailsScreen)
            {
                if (_targetPanel == null) return;

                double panelWidth = _targetPanel.Bounds.Width;
                double panelHeight = _targetPanel.Bounds.Height;
                if (panelWidth <= 0 || panelHeight <= 0) return;

                double scaleX = panelWidth / 1920.0;
                double scaleY = panelHeight / 1080.0;

                double previewLeft = panelWidth > 1920
                    ? (panelWidth - 1920.0) / 2.0 + 482.0
                    : 482.0 * scaleX;

                double cardWidth = Math.Min(385.0, Math.Max(260.0, previewLeft - 30.0));
                _card.Width = cardWidth;
                _card.Height = 482.0 * scaleY;
                _card.MaxHeight = 482.0 * scaleY;

                double leftMargin = Math.Max(16.0, previewLeft - cardWidth - 10.0);
                double topMargin = Math.Max(70.0, 134.0 * scaleY);

                _card.Margin = new Thickness(leftMargin, topMargin, 0, 0);
            }

            private void Attach()
            {
                if (_host.GetVisualRoot() == null) return;

                var detailsScreen = _host.GetVisualAncestors()
                    .FirstOrDefault(v => v.GetType().Name == "DetailsScreen") as Control;

                if (_card.Parent == null)
                {
                    _targetPanel = detailsScreen?.GetVisualDescendants()
                        .OfType<Grid>()
                        .FirstOrDefault(g => g.Bounds.Width > 800 && g.Bounds.Height > 400);

                    if (_targetPanel != null)
                    {
                        if (_targetPanel is Grid g && g.RowDefinitions.Count > 0)
                            Grid.SetRowSpan(_card, g.RowDefinitions.Count);
                        if (_targetPanel is Grid g2 && g2.ColumnDefinitions.Count > 0)
                            Grid.SetColumnSpan(_card, g2.ColumnDefinitions.Count);

                        _targetPanel.Children.Add(_card);
                        UpdateAdaptiveLayout(detailsScreen);
                    }
                    else
                    {
                        return;
                    }
                }

                _currentBlueprint = null;
                _activeTask = null;
                _timer.Start();
                SafeTick();
            }

            private void Detach()
            {
                _timer.Stop();
                (_card.Parent as Panel)?.Children.Remove(_card);
                _targetPanel = null;
            }

            private void SafeTick()
            {
                try
                {
                    if (_host == null || !_host.IsLoaded || _host.GetVisualRoot() == null) return;
                    object dc = _host.DataContext;
                    if (dc == null) return;
                    if (dc == null) return;
                    object actionHandler = GetMemberValue(dc, "_actionHandler");
                    var detailsScreen = _host.GetVisualAncestors()
                        .FirstOrDefault(v => v.GetType().Name == "DetailsScreen") as Control;

                    object lifetime = FindLifetimeInObject(actionHandler)
                                ?? FindLifetimeInObject(dc)
                                ?? FindLifetimeInObject(detailsScreen?.DataContext);

                    if (lifetime == null)
                        LastLifetime.TryGetTarget(out lifetime);
                    else
                        LastLifetime.SetTarget(lifetime);

                    if (lifetime == null)
                        lifetime = detailsScreen?.DataContext ?? (object)System.Threading.CancellationToken.None;

                    if (lifetime == null)
                        lifetime = detailsScreen?.DataContext ?? (object)System.Threading.CancellationToken.None;

                    object bp = GetMemberValue(dc, "_blueprintViewModel")
                             ?? GetMemberValue(actionHandler, "_blueprintViewModel")
                             ?? GetMemberValue(detailsScreen?.DataContext, "ViewModel");

                    if (bp == null)
                    {
                        _card.IsVisible = false;
                        _currentBlueprint = null;
                        return;
                    }

                    _card.IsVisible = true;

                    if (_activeTask != null)
                    {
                        CheckLoadTask();
                        return;
                    }

                    if (bp == _currentBlueprint)
                        return;

                    _currentBlueprint = bp;
                    StartLoadBlueprint(bp, lifetime);
                }
                catch (Exception ex)
                {
                    Plugin.LogOnce("BlueprintCardTick", $"BlueprintCard tick error: {ex}");
                }
            }
            private void StartLoadBlueprint(object bp, object lifetime)
            {
                object model = GetMemberValue(bp, "Model");
                if (model == null) return;
                string cacheKey = GetBlueprintCacheKey(bp, model);
                if (cacheKey != null && BlueprintCache.TryGetValue(cacheKey, out var cached))
                {
                    RenderCachedResult(cached.blockCount, cached.items);
                    return;
                }

                RenderMessage(IsRussian ? "Считаем детали чертежа..." : "Calculating blueprint materials...", InfoBrush);
                var loadMethod = model?.GetType().GetMethods(AllFlags)
                    .FirstOrDefault(m => m.Name == "TryLoadGridAsync");

                if (loadMethod == null)
                {
                    RenderMessage(IsRussian ? "Не удалось прочитать модель чертежа." : "Unable to read blueprint model.", MissingBrush);
                    return;
                }

                var args = loadMethod.GetParameters().Select(p =>
                {
                    if (p.ParameterType.IsInstanceOfType(lifetime) || p.ParameterType == typeof(object))
                        return lifetime;
                    if (p.HasDefaultValue)
                        return p.DefaultValue;
                    return p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
                }).ToArray();

                _activeTask = loadMethod.Invoke(model, args);
            }

            private void CheckLoadTask()
            {
                try
                {
                    Type taskType = _activeTask.GetType();
                    object awaiter = taskType.GetMethod("GetAwaiter", Type.EmptyTypes)?.Invoke(_activeTask, null);
                    bool isCompleted = false;

                    if (awaiter != null)
                    {
                        var awProp = awaiter.GetType().GetProperty("IsCompleted", AllFlags);
                        if (awProp != null && awProp.GetValue(awaiter) is bool b)
                            isCompleted = b;
                    }
                    else
                    {
                        var prop = taskType.GetProperty("IsCompleted", AllFlags);
                        if (prop != null && prop.GetValue(_activeTask) is bool b)
                            isCompleted = b;
                    }

                    if (!isCompleted)
                        return;

                    object task = _activeTask;
                    _activeTask = null;

                    object bundle = null;
                    if (awaiter != null)
                    {
                        bundle = awaiter.GetType().GetMethod("GetResult", Type.EmptyTypes)?.Invoke(awaiter, null);
                    }

                    if (bundle == null)
                    {
                        var tryGet = taskType.GetMethods().FirstOrDefault(m => m.Name == "TryGetResult" && m.GetParameters().Length == 1);
                        if (tryGet != null)
                        {
                            var callArgs = Array.CreateInstance(typeof(object), 1);
                            if (tryGet.Invoke(task, (object[])callArgs) is bool ok && ok)
                                bundle = callArgs.GetValue(0);
                        }
                    }

                    if (bundle == null)
                    {
                        RenderMessage(IsRussian ? "Чертёж пуст или повреждён." : "Blueprint is empty or damaged.", MissingBrush);
                        return;
                    }

                    AnalyzeAndRender(bundle);
                }
                catch (Exception ex)
                {
                    _activeTask = null;
                    Plugin.LogOnce("CheckLoadTask", $"CheckLoadTask error: {ex}");
                    RenderMessage(IsRussian ? $"Ошибка чтения: {ex.Message}" : $"Load error: {ex.Message}", MissingBrush);
                }
            }
            private static string FormatItemName(ItemDefinition itemDef)
            {
                string raw = itemDef.ToString();
                int lastSlash = raw.LastIndexOfAny(new[] { '\\', '/' });
                string name = lastSlash >= 0 ? raw.Substring(lastSlash + 1) : raw;

                int spaceIdx = name.IndexOf(' ');
                if (spaceIdx > 0) name = name.Substring(0, spaceIdx);

                int baseIdx = name.IndexOf("_Base", StringComparison.OrdinalIgnoreCase);
                if (baseIdx > 0) name = name.Substring(0, baseIdx);

                int floatIdx = name.IndexOf("Item_FloatingObject", StringComparison.OrdinalIgnoreCase);
                if (floatIdx > 0) name = name.Substring(0, floatIdx);

                if (name.EndsWith(".def", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - 4);
                if (name.StartsWith("Item", StringComparison.OrdinalIgnoreCase) && name.Length > 4)
                    name = name.Substring(4);
                if (name.EndsWith("_Item", StringComparison.OrdinalIgnoreCase) && name.Length > 5)
                    name = name.Substring(0, name.Length - 5);
                if (name.EndsWith("Item", StringComparison.OrdinalIgnoreCase) && name.Length > 4)
                    name = name.Substring(0, name.Length - 4);

                if (!IsRussian)
                {
                    return name switch
                    {
                        "SteelPlate" => "Steel Plate",
                        "Heavy-dutyPlate" or "HeavyDutyPlate" => "Heavy-Duty Plate",
                        "Ultra-resistantPlate" or "UltraResistantPlate" => "Ultra-Resistant Plate",
                        "ConstructionComponent" or "ConstructionComp" => "Construction Comp.",
                        "InteriorPlate" => "Interior Plate",
                        "MetalGrid" => "Metal Grid",
                        "SmallTube" or "SteelTube" => "Small Tube",
                        "LargeTube" => "Large Tube",
                        "BulletproofGlass" => "Bulletproof Glass",
                        "ElectronicParts" => "Electronic Parts",
                        "CombustionChamber" => "Combustion Chamber",
                        "TurbineBlades" => "Turbine Blades",
                        "PermanentMagnet" => "Permanent Magnet",
                        "IonChamber" => "Ion Chamber",
                        "IonAccelerator" => "Ion Accelerator",
                        "PlatinumElectrode" => "Platinum Electrode",
                        "ReactorCore" => "Reactor Core",
                        "GoldThread" => "Gold Thread",
                        "ReactorComponent" => "Reactor Comp.",
                        "ThrustComponent" => "Thruster Comp.",
                        "Radio-commModule" or "RadioCommModule" => "Radio-Comm Module",
                        "GravityCore" => "Gravity Core",
                        "SilverRod" => "Silver Rod",
                        "RadiationShielding" => "Radiation Shielding",
                        "ChemicalSynthesizer" => "Chemical Synthesizer",
                        "LeadBar" => "Lead Bar",
                        "MagnesiumPowder" => "Magnesium Powder",
                        "ChromeCoating" => "Chrome Coating",
                        "TitaniumSheetpartial" or "TitaniumSheet" => "Titanium Sheet",
                        "SolarCell" => "Solar Cell",
                        "PowerCell" => "Power Cell",
                        _ => name
                    };
                }

                return name switch
                {
                    "SteelPlate" => "Стальная плита",
                    "Heavy-dutyPlate" or "HeavyDutyPlate" => "Усиленная плита",
                    "Ultra-resistantPlate" or "UltraResistantPlate" => "Сверхпрочная плита",
                    "ConstructionComponent" or "ConstructionComp" => "Строит. компонент",
                    "InteriorPlate" => "Внутр. пластина",
                    "MetalGrid" => "Металл. решётка",
                    "SmallTube" or "SteelTube" => "Малая труба",
                    "LargeTube" => "Большая труба",
                    "Motor" => "Мотор",
                    "Display" => "Экран",
                    "BulletproofGlass" or "Glass" => "Стекло",
                    "Computer" => "Компьютер",
                    "ElectronicParts" => "Электроника",
                    "Wire" => "Провода",
                    "Compressor" => "Компрессор",
                    "CombustionChamber" => "Камера сгорания",
                    "TurbineBlades" => "Лопатки турбины",
                    "PermanentMagnet" => "Постоянный магнит",
                    "IonChamber" => "Ионная камера",
                    "IonAccelerator" => "Ионный ускоритель",
                    "PlatinumElectrode" => "Платиновый электрод",
                    "ReactorCore" => "Ядро реактора",
                    "GoldThread" => "Золотая нить",
                    "ReactorComponent" => "Комп. реактора",
                    "ThrustComponent" => "Детали ускорителя",
                    "GravityGeneratorComponent" => "Комп. гравигенератора",
                    "MedicalComponent" => "Мед. компоненты",
                    "RadioCommunicationComponent" => "Радиокомпоненты",
                    "DetectorComponent" => "Комп. детектора",
                    "SolarCell" => "Солнечная ячейка",
                    "PowerCell" => "Энергоячейка",
                    "Girder" => "Балка",
                    "Superconductor" => "Сверхпроводник",
                    "Canvas" => "Полотно",
                    "Laser" => "Лазер",
                    "Radio-commModule" or "RadioCommModule" => "Модуль радиосвязи",
                    "Motherboard" => "Материнская плата",
                    "GravityCore" => "Гравитационное ядро",
                    "SilverRod" => "Серебряный стержень",
                    "RadiationShielding" => "Радиац. защита",
                    "ChemicalSynthesizer" => "Хим. синтезатор",
                    "Mainframe" => "Мейнфрейм",
                    "LeadBar" => "Свинцовый слиток",
                    "MagnesiumPowder" => "Порошок магния",
                    "ChromeCoating" => "Хромовое покрытие",
                    "TitaniumSheetpartial" or "TitaniumSheet" => "Титановый лист",
                    _ => name
                };
            }
            private static CubeBlockDefinition ResolveCubeBlock(object definition)
            {
                if (definition == null) return null;
                if (definition is CubeBlockDefinition direct) return direct;

                if (GetMemberValue(definition, "Definitions") is IEnumerable defs)
                {
                    foreach (var d in defs)
                    {
                        if (d is CubeBlockDefinition sub)
                            return sub;
                    }
                }
                return null;
            }

            private static List<object> ExtractItems(object rawCollection)
            {
                var list = new List<object>();
                if (rawCollection is not IEnumerable items) return list;

                foreach (var item in items)
                {
                    if (item == null) continue;
                    if (item != null && item.GetType().Name.StartsWith("KeyValuePair"))
                    {
                        var valProp = item.GetType().GetProperty("Value");
                        list.Add(valProp?.GetValue(item));
                    }
                    else
                    {
                        list.Add(item);
                    }
                }
                return list;
            }

            private void AnalyzeAndRender(object bundle)
            {
                object currentModel = GetMemberValue(_currentBlueprint, "Model");
                string currentCacheKey = GetBlueprintCacheKey(_currentBlueprint, currentModel);
                var requiredItems = new Dictionary<ItemDefinition, long>();
                var seen = new HashSet<object>();
                int blockCount = 0;

                void AddBlockCost(CubeBlockDefinition def)
                {
                    if (def == null) return;
                    blockCount++;
                    using var buf = Keen.VRage.Library.Memory.Buffer.Inline10<ItemAmount>("BpCheck");
                    def.GetItemsForProgress(buf, 0f, 1f);
                    for (int i = 0; i < buf.Count; i++)
                    {
                        if (i >= buf.Count) break; var item = buf[i].Item;
                        long amt = (long)buf[i].Amount;
                        if (item != null && amt > 0)
                        {
                            requiredItems[item] = requiredItems.TryGetValue(item, out long cur) ? cur + amt : amt;
                        }
                    }
                }

                void Walk(object entity)
                {
                    if (entity == null || !seen.Add(entity))
                        return;

                    foreach (var item2 in ExtractItems(GetMemberValue(entity, "ObjectBuilders")))
                    {
                        if (item2 == null || item2.GetType().Name != "HierarchyComponentObjectBuilder")
                            continue;

                        foreach (var item3 in ExtractItems(GetMemberValue(item2, "Children")))
                        {
                            if (item3 == null) continue;
                            object defObj = GetMemberValue(item3, "Definition");
                            CubeBlockDefinition cubeDef = ResolveCubeBlock(defObj);

                            if (cubeDef == null)
                            {
                                if (defObj != null)
                                    Walk(item3);
                            }
                            else
                            {
                                AddBlockCost(cubeDef);

                                foreach (var item4 in ExtractItems(GetMemberValue(item3, "ObjectBuilders")))
                                {
                                    if (item4?.GetType().Name == "HierarchyComponentObjectBuilder")
                                    {
                                        foreach (var item5 in ExtractItems(GetMemberValue(item4, "Children")))
                                        {
                                            object subDef = GetMemberValue(item5, "Definition");
                                            if (ResolveCubeBlock(subDef) == null && subDef != null)
                                                Walk(item5);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                object root = GetMemberValue(bundle, "Bundle") ?? bundle;
                if (root == null) return;
                foreach (var rootItem in ExtractItems(GetMemberValue(root, "Builders"))) { if (rootItem == null) continue;
                {
                    if (ResolveCubeBlock(GetMemberValue(rootItem, "Definition")) == null) Walk(rootItem); }
                }

                if (requiredItems.Count == 0)
                {
                    RenderMessage(
                        IsRussian ? $"Блоков в чертеже: {blockCount} (нет данных о деталях)" : $"Blocks in blueprint: {blockCount} (no component data)",
                        InfoBrush);
                    return;
                }
                var availableItems = new Dictionary<ItemDefinition, long>();
                var visited = new HashSet<InventoryComponent>();

                void CountInventory(InventoryComponent inv)
                {
                    if (inv == null || inv.Entity == null || inv.Entity.Scene == null || !visited.Add(inv))
                        return;

                    try
                    {
                        foreach (var itemDef in requiredItems.Keys)
                        {
                            long cnt = (long)inv.CountItem(itemDef);
                            if (cnt > 0)
                            {
                                availableItems[itemDef] = availableItems.TryGetValue(itemDef, out long cur) ? cur + cnt : cnt;
                            }
                        }
                    }
                    catch { }
                }

                InventoryRegistryPatch.InvalidateCache(); if (Se2SessionHelper.TryGetLocalPlayer(out IdentityId localIdentity, out _))
                {
                    foreach (var inv in InventoryRegistryPatch.GetSnapshot())
                    {
                        if (inv?.Entity != null && Se2SessionHelper.HasContainerAccess(inv.Entity, localIdentity))
                        {
                            try { CountInventory(inv); } catch { }
                        }
                    }
                }

                if (currentCacheKey != null)
                {
                    BlueprintCache[currentCacheKey] = (blockCount, requiredItems);
                }

                RenderCachedResult(blockCount, requiredItems);
            }

            private void RenderCachedResult(int blockCount, Dictionary<ItemDefinition, long> requiredItems)
            {
                var availableItems = new Dictionary<ItemDefinition, long>();
                var visited = new HashSet<InventoryComponent>();

                void CountInventory(InventoryComponent inv)
                {
                    if (inv == null || inv.Entity == null || inv.Entity.Scene == null || !visited.Add(inv))
                        return;

                    try
                    {
                        foreach (var itemDef in requiredItems.Keys)
                        {
                            long cnt = (long)inv.CountItem(itemDef);
                            if (cnt > 0)
                            {
                                availableItems[itemDef] = availableItems.TryGetValue(itemDef, out long cur) ? cur + cnt : cnt;
                            }
                        }
                    }
                    catch { }
                }

                InventoryRegistryPatch.InvalidateCache(); if (Se2SessionHelper.TryGetLocalPlayer(out IdentityId localIdentity, out _))
                {
                    foreach (var inv in InventoryRegistryPatch.GetSnapshot())
                    {
                        if (inv?.Entity != null && Se2SessionHelper.HasContainerAccess(inv.Entity, localIdentity))
                        {
                            try { CountInventory(inv); } catch { }
                        }
                    }
                }

                _rows.Children.Clear();
                _rows.Children.Add(new TextBlock
                {
                    Text = IsRussian
                        ? $"Проверка материалов ({blockCount:N0} бл.)"
                        : $"Blueprint Materials ({blockCount:N0} blocks)",
                    Foreground = HeaderBrush,
                    FontSize = 16.5,
                    FontWeight = FontWeight.Bold
                });

                bool allEnough = true;
                foreach (var kv in requiredItems.OrderByDescending(x => x.Value))
                {
                    ItemDefinition itemDef = kv.Key;
                    long need = kv.Value;
                    long have = availableItems.TryGetValue(itemDef, out long h) ? h : 0;
                    long missing = Math.Max(0, need - have);
                    if (missing > 0) allEnough = false;

                    string cleanName = FormatItemName(itemDef);
                    string statusText = missing == 0
                        ? $"{have:N0} / {need:N0}"
                        : $"{have:N0} / {need:N0} (-{missing:N0})";

                    var rowGrid = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                        Margin = new Thickness(0, 3, 0, 0)
                    };

                    var nameText = new TextBlock
                    {
                        Text = cleanName,
                        Foreground = missing == 0 ? OkBrush : MissingBrush,
                        FontSize = 14.0,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(nameText, 1);
                    rowGrid.Children.Add(nameText);

                    var rightText = new TextBlock
                    {
                        Text = statusText,
                        Foreground = missing == 0 ? OkBrush : MissingBrush,
                        FontSize = 14.0,
                        FontWeight = FontWeight.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(8, 0, 0, 0)
                    };
                    Grid.SetColumn(rightText, 2);
                    rowGrid.Children.Add(rightText);

                    _rows.Children.Add(rowGrid);
                }

                _rows.Children.Add(new TextBlock
                {
                    Text = allEnough
                        ? (IsRussian ? "Всего хватает для постройки!" : "All materials available!")
                        : (IsRussian ? "Не хватает ресурсов на складе" : "Missing materials in storage"),
                    Foreground = allEnough ? OkBrush : MissingBrush,
                    FontSize = 16.0,
                    FontWeight = FontWeight.Bold,
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }

            private void RenderMessage(string text, IBrush brush)
            {
                _rows.Children.Clear();
                _rows.Children.Add(new TextBlock
                {
                    Text = IsRussian ? "Проверка материалов" : "Blueprint Materials",
                    Foreground = HeaderBrush,
                    FontSize = 18.0,
                    FontWeight = FontWeight.Bold
                });
                _rows.Children.Add(new TextBlock
                {
                    Text = text,
                    Foreground = brush,
                    FontSize = 15.0,
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }
    }
}
