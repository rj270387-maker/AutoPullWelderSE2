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
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.Items;
using Keen.Game2.Simulation.WorldObjects.Tools;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Plugins;
using Keen.VRage.DCS.Components;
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
                var harmony = new Harmony("com.custom.se2.autopullwelder");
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
            try
            {
                File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }
    }
    internal static class LocalPlayerHelper
    {
        private const BindingFlags AllFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        public static Entity GetLocalControlledEntity()
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type sessionType = null;
                    try { sessionType = asm.GetTypes().FirstOrDefault(t => t.Name == "GameSession" || t.Name == "MySession" || t.Name == "Session"); } catch { continue; }
                    if (sessionType == null) continue;

                    object inst = GetMember(sessionType, null, "Static") ?? GetMember(sessionType, null, "Instance") ?? GetMember(sessionType, null, "Current");
                    if (inst == null) continue;

                    object player = GetMember(sessionType, inst, "LocalPlayer") ?? GetMember(sessionType, inst, "Player");
                    if (player == null) continue;

                    object ctrl = GetMember(player.GetType(), player, "ControlledEntity") ?? GetMember(player.GetType(), player, "Character") ?? GetMember(player.GetType(), player, "Entity");
                    if (ctrl is Entity ent) return ent;
                    if (ctrl != null && GetMember(ctrl.GetType(), ctrl, "Entity") is Entity inner) return inner;
                }
            }
            catch { }
            return null;
        }

        public static bool IsCreativeOrRawMode(IntegrityToolComponent tool)
        {
            try
            {
                if (tool != null)
                {
                    object mode = GetMember(tool.GetType(), tool, "WeldMode") ?? GetMember(tool.GetType(), tool, "Mode") ?? GetMember(tool.GetType(), tool, "CurrentMode");
                    if (mode != null && mode.ToString().IndexOf("Raw", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }

                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type secretsType = null;
                    try { secretsType = asm.GetTypes().FirstOrDefault(t => t.Name == "SecretsOfTheWorld"); } catch { continue; }
                    if (secretsType == null) continue;

                    object inst = GetMember(secretsType, null, "Instance") ?? GetMember(secretsType, null, "Static") ?? GetMember(secretsType, null, "Current");
                    if (inst == null) continue;

                    object isCreative = GetMember(secretsType, inst, "IsCreativeMode") ?? GetMember(secretsType, inst, "CreativeMode") ?? GetMember(secretsType, inst, "IsCreative");
                    if (isCreative is bool b && b) return true;
                }
            }
            catch { }
            return false;
        }

        private static object GetMember(Type t, object target, string name)
        {
            while (t != null)
            {
                var p = t.GetProperty(name, AllFlags);
                if (p != null && p.GetIndexParameters().Length == 0) return p.GetValue(target);
                var f = t.GetField(name, AllFlags);
                if (f != null) return f.GetValue(target);
                t = t.BaseType;
            }
            return null;
        }
    }

        [HarmonyPatch]
    public static class InventoryRegistryPatch
    {
        private static readonly HashSet<InventoryComponent> ActiveInventories = new();
        private static readonly object Sync = new();
        private static bool _sceneScanned;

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
                    if (rel != null) ActiveInventories.Add(rel);
            }
        }

        public static List<InventoryComponent> GetSnapshot(Entity playerEntity)
        {
            if (!_sceneScanned && playerEntity?.Scene != null)
            {
                _sceneScanned = true;
                ScanSceneOnce(playerEntity.Scene);
            }

            lock (Sync)
            {
                ActiveInventories.RemoveWhere(i => i == null || i.Entity == null);
                return ActiveInventories.ToList();
            }
        }

        private static void ScanSceneOnce(object scene)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var visited = new HashSet<object>();

                void InspectObject(object obj, int depth)
                {
                    if (obj == null || depth > 4 || !visited.Add(obj)) return;

                    if (obj is InventoryComponent inv)
                    {
                        Register(inv);
                        return;
                    }

                    if (obj is Entity ent)
                    {
                        foreach (var comp in ent.Components)
                            if (comp is InventoryComponent cInv) Register(cInv);
                        return;
                    }

                    if (obj is IEnumerable seq && obj is not string)
                    {
                        int count = 0;
                        foreach (var item in seq)
                        {
                            if (++count > 2000) break;
                            if (item is InventoryComponent sInv) Register(sInv);
                            else if (item is Entity sEnt) InspectObject(sEnt, depth + 1);
                            else if (item != null && item.GetType().Name.StartsWith("KeyValuePair"))
                            {
                                var val = item.GetType().GetProperty("Value")?.GetValue(item);
                                InspectObject(val, depth + 1);
                            }
                        }
                        return;
                    }

                    Type t = obj.GetType();
                    if (t.IsPrimitive || t == typeof(string) || t.IsEnum) return;

                    foreach (var f in t.GetFields(flags))
                    {
                        string fn = f.Name;
                        if (fn.IndexOf("Entit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            fn.IndexOf("Invent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            fn.IndexOf("Component", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            fn.IndexOf("Grid", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            fn.IndexOf("World", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            InspectObject(f.GetValue(obj), depth + 1);
                        }
                    }
                }

                InspectObject(scene, 0);
                Plugin.Log($"Scene initial scan complete. Registered inventories: {ActiveInventories.Count}");
            }
            catch (Exception ex)
            {
                Plugin.Log($"Scene scan error: {ex.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(IntegrityToolComponent), "SecureItemForWeld")]
    public static class SecureItemForWeldPatch
    {
        private static readonly PropertyInfo InventoryProp =
            AccessTools.Property(typeof(IntegrityToolComponent), "Inventory");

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

                var playerInventory = InventoryProp?.GetValue(__instance) as InventoryComponent;
                if (playerInventory == null)
                    return;

                if (LocalPlayerHelper.IsCreativeOrRawMode(__instance))
                    return;

                Entity localEntity = LocalPlayerHelper.GetLocalControlledEntity();
                if (localEntity != null)
                {
                    Entity toolOwner = playerInventory.Entity ?? __instance.Entity;
                    if (toolOwner != null && toolOwner != localEntity)
                        return;
                }

                int reservedTypeCount = 0;
                for (int i = 0; i < reservedItems.Length; i++)
                {
                    if (reservedItems[i] == requiredItem)
                        reservedTypeCount++;
                }

                FixedPoint prepaid = block?.CountPrepaidItem(requiredItem) ?? (FixedPoint)0;
                FixedPoint availableNow = prepaid + playerInventory.CountItem(requiredItem);

                if (availableNow >= (FixedPoint)(reservedTypeCount + 1))
                    return;

                using var neededBuffer = Keen.VRage.Library.Memory.Buffer.Inline10<ItemAmount>("AutoPullSecure");
                blockType.GetItemsForProgress(neededBuffer, currentBuildProgress, 1f);

                FixedPoint totalMissingForRequired = (FixedPoint)1;
                for (int i = 0; i < neededBuffer.Count; i++)
                {
                    if (neededBuffer[i].Item == requiredItem)
                    {
                        FixedPoint haveTotal = (block?.CountPrepaidItem(requiredItem) ?? (FixedPoint)0)
                                               + playerInventory.CountItem(requiredItem);
                        FixedPoint diff = neededBuffer[i].Amount - haveTotal;
                        if (diff > (FixedPoint)0)
                            totalMissingForRequired = diff;
                        break;
                    }
                }

                PullFromAvailableInventories(__instance, block, playerInventory, requiredItem, totalMissingForRequired);
            }
            catch (Exception ex)
            {
                Plugin.Log($"Error in SecureItemForWeld Prefix: {ex.Message}");
            }
        }

        private static void PullFromAvailableInventories(
            IntegrityToolComponent tool,
            CubeBlockComponent targetBlock,
            InventoryComponent playerInventory,
            ItemDefinition itemDef,
            FixedPoint amountNeeded)
        {
            var checkedInventories = new HashSet<InventoryComponent>();
            FixedPoint remaining = amountNeeded;

            if (targetBlock?.Entity != null)
            {
                if (TryPullFromEntityAndNetwork(targetBlock.Entity, playerInventory, itemDef, ref remaining, checkedInventories))
                    return;
            }

            foreach (var related in playerInventory.GetAllRelatedInventories())
            {
                if (TryPullFromSingleInventory(related, playerInventory, itemDef, ref remaining, checkedInventories))
                    return;
            }

            Entity playerEnt = playerInventory.Entity ?? tool?.Entity;
            if (playerEnt != null)
            {
                foreach (var inv in FindNearbyAccessibleInventories(playerEnt, 100.0))
                {
                    if (TryPullFromSingleInventory(inv, playerInventory, itemDef, ref remaining, checkedInventories))
                        return;
                }
            }
        }

        private static bool TryPullFromEntityAndNetwork(
            Entity entity,
            InventoryComponent playerInventory,
            ItemDefinition itemDef,
            ref FixedPoint remaining,
            HashSet<InventoryComponent> visited)
        {
            if (entity == null)
                return false;

            foreach (var comp in entity.Components)
            {
                if (comp is InventoryComponent inv)
                {
                    if (TryPullFromSingleInventory(inv, playerInventory, itemDef, ref remaining, visited))
                        return true;

                    foreach (var related in inv.GetAllRelatedInventories())
                    {
                        if (TryPullFromSingleInventory(related, playerInventory, itemDef, ref remaining, visited))
                            return true;
                    }
                }
            }

            return false;
        }

        private static bool TryPullFromSingleInventory(
            InventoryComponent source,
            InventoryComponent targetPlayerInv,
            ItemDefinition itemDef,
            ref FixedPoint remaining,
            HashSet<InventoryComponent> visited)
        {
            if (source == null || source == targetPlayerInv || !visited.Add(source))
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

        private static IEnumerable<InventoryComponent> FindNearbyAccessibleInventories(Entity playerEntity, double maxDistance)
        {
            var result = new List<InventoryComponent>();
            try
            {
                foreach (var invItem in InventoryRegistryPatch.GetSnapshot(playerEntity))
                {
                    Entity ent = invItem?.Entity;
                    if (ent == null || ent == playerEntity)
                        continue;

                    if (!HasAccessToEntity(ent, playerEntity))
                        continue;

                    result.Add(invItem);
                    foreach (var rel in invItem.GetAllRelatedInventories())
                        if (rel != null) result.Add(rel);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log($"Nearby inventory scan error: {ex.Message}");
            }
            return result;
        }

        private static bool HasAccessToEntity(Entity target, Entity player)
        {
            try
            {
                var accessMethod = target.GetType().GetMethod("CanAccess", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (accessMethod != null)
                {
                    var pars = accessMethod.GetParameters();
                    if (pars.Length == 1 && pars[0].ParameterType.IsInstanceOfType(player))
                        return Convert.ToBoolean(accessMethod.Invoke(target, new object[] { player }));
                }

                string name = target.ToString() ?? "";
                if (name.IndexOf("Delivery", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false;
            }
            catch { }
            return true;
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

            // Ищем TerminalBlueprintsScreenViewModel по короткому имени во всех сборках игры
            Type bpTabType = AppDomain.CurrentDomain.GetAssemblies()
                .SelectMany(a => { try { return a.GetTypes(); } catch { return Array.Empty<Type>(); } })
                .FirstOrDefault(t => t.Name == "TerminalBlueprintsScreenViewModel");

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
                {
                    LastLifetime.SetTarget(foundLifetime);
                }

                if (__instance is Control host)
                {
                    new MaterialCheckCard(host);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log($"BlueprintWindow init error: {ex.Message}");
            }
        }
        private static object GetMemberValue(object obj, string name)
        {
            if (obj == null) return null;
            Type t = obj.GetType();
            while (t != null)
            {
                var prop = t.GetProperty(name, AllFlags);
                if (prop != null && prop.GetIndexParameters().Length == 0)
                    return prop.GetValue(obj);

                var field = t.GetField(name, AllFlags);
                if (field != null)
                    return field.GetValue(obj);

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

            public MaterialCheckCard(Control host)
            {
                _host = host;
                _card = new Border
                {
                    Width = 385.0,
                    MaxHeight = 455.0,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(455, 134, 0, 0),
                    Padding = new Thickness(12, 10, 8, 10),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1.2),
                    Background = new SolidColorBrush(Color.FromArgb(232, 16, 22, 28)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(215, 75, 130, 170)),
                    ZIndex = 999,
                    Child = new ScrollViewer
                    {
                        Content = _rows,
                        MaxHeight = 430.0
                    },
                    IsVisible = false
                };

                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                _timer.Tick += (s, e) => SafeTick();

                _host.AttachedToVisualTree += (s, e) => Dispatcher.UIThread.Post(Attach);
                _host.DetachedFromVisualTree += (s, e) => Detach();
            }

            private void UpdateAdaptiveLayout(Control detailsScreen)
            {
                if (_targetPanel == null || detailsScreen == null) return;

                double panelWidth = _targetPanel.Bounds.Width;
                double panelHeight = _targetPanel.Bounds.Height;
                if (panelWidth <= 0 || panelHeight <= 0) return;

                // Ищем центральный блок с превью чертежа, чтобы прижаться точно к его левому верхнему краю
                var previewControl = detailsScreen.GetVisualDescendants()
                    .OfType<Control>()
                    .FirstOrDefault(c => c.Bounds.Width > 350 && c.Bounds.Width < panelWidth * 0.65 &&
                                         c.Bounds.Height > 220 && c.Name != null &&
                                         (c.Name.Contains("Preview", StringComparison.OrdinalIgnoreCase) ||
                                          c.Name.Contains("Image", StringComparison.OrdinalIgnoreCase) ||
                                          c.Name.Contains("Media", StringComparison.OrdinalIgnoreCase)));

                if (previewControl != null)
                {
                    var pos = previewControl.TranslatePoint(new Point(0, 0), _targetPanel);
                    if (pos.HasValue && pos.Value.X > _card.Width + 20)
                    {
                        _card.Margin = new Thickness(
                            Math.Max(16, pos.Value.X - _card.Width - 10),
                            Math.Max(60, pos.Value.Y),
                            0, 0);
                        return;
                    }
                }

                // Резервный адаптивный расчёт для любых соотношений сторон (16:9, 21:9, 32:9)
                double scaleX = panelWidth / 1920.0;
                double scaleY = panelHeight / 1080.0;
                double leftMargin = panelWidth > 1920
                    ? (panelWidth - 1920.0) / 2.0 + 455.0
                    : 455.0 * scaleX;

                _card.Margin = new Thickness(
                    Math.Max(20, leftMargin),
                    Math.Max(70, 134.0 * scaleY),
                    0, 0);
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
                    object dc = _host.DataContext;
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

                    if (lifetime == null)
                    {
                        RenderMessage("Откройте чертёж из меню G -> Чертежи в мире.", InfoBrush);
                        return;
                    }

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
                    Plugin.Log($"BlueprintCard tick error: {ex.Message}");
                }
            }

            private void StartLoadBlueprint(object bp, object lifetime)
            {
                RenderMessage("Считаем детали чертежа...", InfoBrush);

                object model = GetMemberValue(bp, "Model");
                var loadMethod = model?.GetType().GetMethods(AllFlags)
                    .FirstOrDefault(m => m.Name == "TryLoadGridAsync");

                if (loadMethod == null)
                {
                    RenderMessage("Не удалось прочитать модель чертежа.", MissingBrush);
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
                        RenderMessage("Чертёж пуст или повреждён.", MissingBrush);
                        return;
                    }

                    AnalyzeAndRender(bundle);
                }
                catch (Exception ex)
                {
                    _activeTask = null;
                    Plugin.Log($"CheckLoadTask error: {ex}");
                    RenderMessage($"Ошибка чтения: {ex.Message}", MissingBrush);
                }
            }

                       private static Avalonia.Controls.Image TryCreateItemIcon(ItemDefinition itemDef)
            {
                return null;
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
                        var item = buf[i].Item;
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
                        if (item2?.GetType().Name != "HierarchyComponentObjectBuilder")
                            continue;

                        foreach (var item3 in ExtractItems(GetMemberValue(item2, "Children")))
                        {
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
                foreach (var rootItem in ExtractItems(GetMemberValue(root, "Builders")))
                {
                    if (ResolveCubeBlock(GetMemberValue(rootItem, "Definition")) == null)
                        Walk(rootItem);
                }

                if (requiredItems.Count == 0)
                {
                    RenderMessage($"Блоков в чертеже: {blockCount} (нет данных о деталях)", InfoBrush);
                    return;
                }

                var availableItems = new Dictionary<ItemDefinition, long>();
                var visited = new HashSet<InventoryComponent>();

                void CountInventory(InventoryComponent inv)
                {
                    if (inv == null || inv.Entity == null || !visited.Add(inv))
                        return;

                    foreach (var itemDef in requiredItems.Keys)
                    {
                        long cnt = (long)inv.CountItem(itemDef);
                        if (cnt > 0)
                        {
                            availableItems[itemDef] = availableItems.TryGetValue(itemDef, out long cur) ? cur + cnt : cnt;
                        }
                    }
                }

                var playerInventories = new HashSet<InventoryComponent>();
                Entity localEntity = LocalPlayerHelper.GetLocalControlledEntity();
                if (localEntity != null)
                {
                    foreach (var comp in localEntity.Components)
                    {
                        if (comp is InventoryComponent inv)
                        {
                            playerInventories.Add(inv);
                            foreach (var rel in inv.GetAllRelatedInventories())
                                if (rel != null) playerInventories.Add(rel);
                        }
                    }
                }

                foreach (var inv in playerInventories)
                    CountInventory(inv);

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

                    var iconImg = TryCreateItemIcon(itemDef);
                    if (iconImg != null)
                    {
                        Grid.SetColumn(iconImg, 0);
                        rowGrid.Children.Add(iconImg);
                    }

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


