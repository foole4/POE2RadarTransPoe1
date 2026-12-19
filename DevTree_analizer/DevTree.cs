using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.Components.Hash;
using ExileCore.PoEMemory.Elements;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared;
using ExileCore.Shared.Enums;
using ExileCore.Shared.Helpers;
using ItemFilterLibrary;
using Microsoft.CodeAnalysis.Scripting;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Linq.Expressions;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Hexa.NET.ImGui;
using Graphics = ExileCore.Graphics;
using ImGuiVector4 = System.Numerics.Vector4;
using Vector2 = System.Numerics.Vector2;

namespace DevTree;

public partial class DevPlugin : BaseSettingsPlugin<DevSetting>
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                                       BindingFlags.FlattenHierarchy;

    private record ParamsAndResult(List<string> Params, object Result, bool WasCalled);

    internal HashSet<(Type DeclaringType, string Name)> IgnoredProperties = [];

    private static readonly IReadOnlySet<MethodInfo> ExcludedMethods = new HashSet<MethodInfo>
    {
        typeof(object).GetMethod("Finalize"),
        typeof(object).GetMethod("Equals", BindingFlags.Public | BindingFlags.Instance, [typeof(object),]),
        typeof(object).GetMethod("Equals", BindingFlags.Public | BindingFlags.Static, [typeof(object), typeof(object),]),
        typeof(object).GetMethod("ReferenceEquals", BindingFlags.Public | BindingFlags.Static, [typeof(object), typeof(object),]),
    };

    private static readonly MethodInfo GetComponentMethod = typeof(Entity).GetMethod("GetComponent");

    private static readonly Dictionary<ushort, (string, Func<long, RemoteMemoryObject>)> HashComponentMap = new Dictionary<ushort, (string, Func<long, RemoteMemoryObject>)>
    {
        [0xC4DF] = ("DeepwaterLantern", RemoteMemoryObject.GetObjectStatic<DeepwaterLantern>)
    };

    private readonly Dictionary<string, MethodInfo> _genericMethodCache = new Dictionary<string, MethodInfo>();
    private readonly Dictionary<string, object> _debugObjects = new Dictionary<string, object>();
    private readonly Dictionary<string, object> _dynamicTabCache = new Dictionary<string, object>();
    private readonly Dictionary<IEquatable<ImmutableId>, int> _collectionSkipValues = [];
    private readonly Dictionary<IEquatable<ImmutableId>, string> _collectionSearchValues = [];
    private readonly Dictionary<IEquatable<ImmutableId>, string> _objectSearchValues = [];
    private readonly Dictionary<IEquatable<ImmutableId>, string> _objectCastValues = [];
    private readonly Dictionary<IEquatable<ImmutableId>, Type> _objectCastTypes = [];
    private readonly ConditionalWeakTable<object, Dictionary<MethodInfo, ParamsAndResult>> _methodParameterInvokeValues = new();

    private readonly ConditionalWeakTable<Type, ConditionalWeakTable<string, Tuple<Func<object, string>, Exception>>> _customDisplayPerStringCache = new();
    private readonly ConditionalWeakTable<string, Type> _typeStringToType = new();
    private readonly Dictionary<Type, Func<object, string>> _customDisplayCache = new();
    private readonly Dictionary<Type, string> _customDisplayCodeStringCache = [];
    private readonly ConditionalWeakTable<Type, Func<object, string>> _defaultToStringMethodCache = [];

    private List<Entity> _debugEntities = [];
    private string _inputFilter = "";
    private string _guiObjAddr = "";
    private MonsterRarity? _selectedRarity;
    private bool _windowState;
    private object _lastHoveredMenuItem = null;
    private bool _showExtendedInfo = false;
    private bool _showNumbersAsHex = false;
    private string _customExpressionInput = "";
    private bool _evalCustomExpressionEveryFrame = true;
    private object _customExpressionObject;
    private HoverItemIcon _storedUiHover;
    private readonly ConditionalWeakTable<string, Task<CustomExpression>> _compileCache = [];
    public Func<List<PluginWrapper>> Plugins;
    private Element UIHoverWithFallback => GameController.IngameState.UIHover switch { null or { Address: 0 } => GameController.IngameState.UIHoverElement, var s => s };

    private delegate string CustomDisplay<T>(T o);
    private delegate object CustomExpression(GameController GameController, GameController GC, HoverItemIcon StoredUiHover, HoverItemIcon UiHover, Graphics Graphics, Graphics G);
    private static ScriptOptions ScriptOptions => ScriptOptions.Default
        .AddReferences(
            typeof(Vector2).Assembly,
            typeof(GameStat).Assembly,
            typeof(Core).Assembly,
            typeof(ItemData).Assembly)
        .AddReferences(typeof(Keys).Assembly)
        .AddImports(
            "System.Collections.Generic",
            "System.Linq",
            "ExileCore",
            "ExileCore.Shared",
            "ExileCore.Shared.Enums",
            "ExileCore.Shared.Helpers",
            "ExileCore.PoEMemory.Components",
            "ExileCore.PoEMemory.MemoryObjects",
            "ExileCore.PoEMemory",
            "ExileCore.PoEMemory.FilesInMemory",
            "System",
            "System.Collections",
            "System.Globalization",
            "System.Reflection",
            "System.Runtime.CompilerServices",
            "System.Threading",
            "System.Windows.Forms",
            "ExileCore.PoEMemory.Elements",
            "ImGuiNET",
            "System.Drawing",
            "System.Numerics",
            "ItemFilterLibrary"
        );

    public override void OnLoad()
    {
        Plugins = () => [];
    }

    public override bool Initialise()
    {
        GameController.SoundController.PreloadSound("alert.wav");
        Force = true;
        IgnoredProperties = Settings.ExclusionSettings.GetExcludedMemberInfos();
        try
        {
            InitObjects();
        }
        catch (Exception e)
        {
            LogError($"{e}");
        }

        Input.RegisterKey(Settings.ToggleWindowKey.Value);
        Input.RegisterKey(Settings.DebugUIHoverItemKey.Value);
        Settings.DebugUIHoverItemKey.OnValueChanged += () => { Input.RegisterKey(Settings.DebugUIHoverItemKey.Value); };
        Settings.ToggleWindowKey.OnValueChanged += () => { Input.RegisterKey(Settings.ToggleWindowKey.Value); };
        Name = "DevTree";
        return true;
    }

    public override void OnPluginDestroyForHotReload()
    {
        ClearCollections();
        base.OnPluginDestroyForHotReload();
    }

    private void ClearCollections()
    {
        _customExpressionObject = null;
        _storedUiHover = null;
        _debugObjects.Clear();
        _collectionSkipValues.Clear();
        _collectionSearchValues.Clear();
        _objectSearchValues.Clear();
        _dynamicTabCache.Clear();
        _methodParameterInvokeValues.Clear();
        _debugEntities.Clear();
        _customDisplayCache.Clear();
    }

    private object _diagnosticArea;
    public override void AreaChange(AreaInstance area)
    {
        _diagnosticArea = area;
        ClearCollections();
        InitObjects();
    }

    private void InitObjects()
    {
        _debugObjects.Clear();
        AddObjects(GameController.Cache);
        AddObjects(GameController);
        AddObjects(GameController.Game);
        AddObjects(GameController.Player, "Player");
        AddObjects(GameController.IngameState, "IngameState");
        AddObjects(GameController.IngameState.IngameUi, "IngameState.IngameUi");
        AddObjects(GameController.IngameState.Data, "IngameState.Data");
        AddObjects(GameController.IngameState.Data.ServerData, "IngameState.Data.ServerData");
        AddObjects(GameController.IngameState.Data.ServerData.PlayerInventories.FirstOrDefault()?.Inventory, "IngameState.Data.ServerData.PlayerInventories[0].Inventory");
        AddObjects(GameController.IngameState.Data.ServerData.PlayerInventories.FirstOrDefault()?.Inventory.Items, "-> Items");
        AddObjects(GameController.IngameState.IngameUi.InventoryPanel[InventoryIndex.PlayerInventory], "IngameState.IngameUi.InventoryPanel[InventoryIndex.PlayerInventory]");
        AddObjects(GameController.IngameState.IngameUi.ItemsOnGroundLabels, "IngameState.IngameUi.ItemsOnGroundLabels");
        var pluginWrappers = Plugins();
        AddObjects(pluginWrappers, "PluginWrappers");
    }

    private void AddObjects(object o, string name = null)
    {
        if (o == null)
        {
            DebugWindow.LogError($"{Name} cant add object to debug.");
            return;
        }

        var type = o.GetType();
        name ??= $"{type.Name}";

        if (o is RemoteMemoryObject or FileInMemory)
        {
            var propertyInfo = type.GetProperty("Address");
            if (propertyInfo != null) name += $" ({(long)propertyInfo.GetValue(o, null):X})##InitObject";
        }

        _debugObjects[name] = o;
    }

    private void InspectObject(object obj, string name, bool makeWindow)
    {
        if (makeWindow)
        {
            if (ImGui.Begin($"Inspect {name}"))
            {
                Debug(obj, new MutableId(), $"inspect.{name}", name: name);
                ImGui.End();
            }
        }
        else
        {
            Debug(obj, new MutableId(), $"inspect.{name}", name: name);
        }
    }

    public override void Render()
    {
        PollElementInspector();
        PollUiDump();
        if (_panelFrames) DrawPanelFrames();
        _customDisplayCodeStringCache.Clear();
        _customDisplayCache.Clear();

        if (Settings.RegisterInspector)
            GameController.RegisterInspector(InspectObject);

        if (Settings.ToggleWindowKey.PressedOnce())
            Settings.ToggleWindowState = !Settings.ToggleWindowState;

        if (!Settings.ToggleWindowState)
            return;

        if (Settings.DebugUIHoverItemKey.PressedOnce())
        {
            var ingameStateUiHover = UIHoverWithFallback;
            var hoverItemIcon = ingameStateUiHover.AsObject<HoverItemIcon>();
            if (ingameStateUiHover.Address != 0)
            {
                _storedUiHover = hoverItemIcon;
                AddObjects(new { Hover = ingameStateUiHover, HoverLikeItem = hoverItemIcon }, "Stored UIHover");
            }
        }

        if (Settings.SaveHoveredDevTreeNodeKey.PressedOnce())
        {
            if (_lastHoveredMenuItem != null)
            {
                AddObjects(_lastHoveredMenuItem, "Stored tree node");
            }
        }

        var isKeyDown = Input.IsKeyDown(Keys.V);
        var keyDown = Input.IsKeyDown(Keys.ControlKey);
        if (isKeyDown && keyDown)
        {
            var clipboardText = GetClipboardText();
            if (!string.IsNullOrWhiteSpace(clipboardText))
            {
                if (clipboardText.StartsWith("0x"))
                    clipboardText = clipboardText[2..];
                if (long.TryParse(clipboardText, NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                        out var parsedAddress) && parsedAddress != 0)
                {
                    var ingameStateUiHover = GameController.Game.GetObject<Element>(parsedAddress);
                    var hoverItemIcon = ingameStateUiHover.AsObject<HoverItemIcon>();
                    AddObjects(new { Hover = ingameStateUiHover, HoverLikeItem = hoverItemIcon }, "Stored UIHover");
                }
            }
        }

        _windowState = Settings.Enable;
        ImGui.Begin($"{Name}", ref _windowState);

        if (Settings.Enable != _windowState)
        {
            Settings.ToggleWindowState = _windowState;
        }

        DrawUiDumpButton();

        if (ImGui.Button("Reload")) InitObjects();

        ImGui.SameLine();
        ImGui.PushItemWidth(200);
        var mem = GameController.Memory;
        var fileRootAddr = mem.AddressOfProcess + mem.BaseOffsets[OffsetsName.FileRoot];
        ImGui.Text($"FileRoot: {fileRootAddr:X}");

        if (Settings.ShowOldEntityControls)
        {
            ImGui.InputTextWithHint("##entityFilter", "Entity filter", ref _inputFilter, 300);

            ImGui.PopItemWidth();
            ImGui.SameLine();
            ImGui.PushItemWidth(128);

            if (ImGui.BeginCombo("Rarity", _selectedRarity?.ToString() ?? "All"))
            {
                foreach (var rarity in Enum.GetValues<MonsterRarity>().Cast<MonsterRarity?>().Append(null))
                {
                    var isSelected = _selectedRarity == rarity;

                    if (ImGui.Selectable(rarity?.ToString() ?? "All", isSelected))
                    {
                        _selectedRarity = rarity;
                    }

                    if (isSelected) ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            ImGui.PopItemWidth();
        }

        ImGui.SameLine();

        if (ImGui.Button("Inspect world entities"))
        {
            var playerGridPos = GameController.Player.GridPosNum;
            _debugEntities = GameController.Entities
                .Where(x => string.IsNullOrEmpty(_inputFilter) ||
                            x.Path.Contains(_inputFilter) ||
                            x.Address.ToString("x").Contains(_inputFilter, StringComparison.OrdinalIgnoreCase))
                .Where(x => _selectedRarity == null || x.GetComponent<ObjectMagicProperties>()?.Rarity == _selectedRarity)
                .Where(x => x.GridPosNum.Distance(playerGridPos) < Settings.NearestEntitiesRange)
                .OrderBy(x => x.GridPosNum.Distance(playerGridPos))
                .ToList();
        }

        if (_debugEntities is { Count: > 0 })
        {
            ImGui.SameLine();
            if (ImGui.Button("Clear entities"))
            {
                _debugEntities.Clear();
            }
        }

        ImGui.SameLine();

        ImGui.Checkbox("Extended info", ref _showExtendedInfo);

        ImGui.SameLine();
        ImGui.Checkbox("Hex numbers", ref _showNumbersAsHex);


        if (!string.IsNullOrEmpty(_customExpressionInput))
        {
            if (ImGui.Checkbox("Eval every frame", ref _evalCustomExpressionEveryFrame))
            {
                _customExpressionObject = null;
            }

            if (ImGui.Button("Save"))
            {
                Settings.CustomExpressions.Content.Add(new CustomExpressionSettings
                    { EvaluateEveryFrame = { Value = _evalCustomExpressionEveryFrame }, Expression = { Value = _customExpressionInput } });
                _customExpressionInput = "";
            }
        }

        if (ImGui.InputTextMultiline("Custom expression##input", ref _customExpressionInput, 10000,
                string.IsNullOrEmpty(_customExpressionInput)
                    ? new Vector2(0, ImGui.GetFrameHeight())
                    : new Vector2(ImGui.GetContentRegionAvail().X, ImGui.CalcTextSize($"^{_customExpressionInput}_").Y + ImGui.GetTextLineHeight())))
        {
            _customExpressionObject = null;
        }

        if (ImGui.BeginChild("tree"))
        {
            foreach (var o in _debugObjects)
            {
                if (TreeNode($"{o.Key}##0", o.Value))
                {
                    ImGui.Indent();

                    try
                    {
                        Debug(o.Value, new MutableId(), $"do:{o.Key}", name: o.Key);
                    }
                    catch (Exception e)
                    {
                        DebugWindow.LogError($"{Name} -> {e}");
                    }

                    finally
                    {
                        ImGui.Unindent();
                        ImGui.TreePop();
                    }
                }
            }

            if (ImGui.TreeNode("UIHover"))
            {
                ImGui.Indent();

                try
                {
                    Debug(UIHoverWithFallback, new MutableId(), "uihover");
                }
                catch (Exception e)
                {
                    DebugWindow.LogError($"UIHover -> {e}");
                }
                finally
                {
                    ImGui.Unindent();
                    ImGui.TreePop();
                }
            }

            if (ImGui.TreeNode("UIHover as Item"))
            {
                ImGui.Indent();

                try
                {
                    Debug(UIHoverWithFallback.AsObject<HoverItemIcon>(), new MutableId(), "uihoveritem");
                }
                catch (Exception e)
                {
                    DebugWindow.LogError($"UIHover -> {e}");
                }
                finally
                {
                    ImGui.Unindent();
                    ImGui.TreePop();
                }
            }

            if (ImGui.TreeNode("Only visible InGameUi"))
            {
                ImGui.Indent();
                var os = GameController.IngameState.IngameUi.Children.Where(x => x.IsVisibleLocal);

                foreach (var el in os)
                {
                    try
                    {
                        if (TreeNode($"{el.GetAddress(Settings.HideAddresses):X} - {el.X}:{el.Y},{el.Width}:{el.Height}##{el.GetHashCode()}", el))
                        {
                            var keyForOffset = $"{el.Address}{el.GetHashCode()}";

                            if (_dynamicTabCache.TryGetValue(keyForOffset, out var offset))
                                ImGui.Text($"Offset: {offset:X}");
                            else
                            {
                                var IngameUi = GameController.IngameState.IngameUi;
                                var pointers = IngameUi.M.ReadPointersArray(IngameUi.Address, IngameUi.Address + 10000);

                                for (var i = 0; i < pointers.Count; i++)
                                {
                                    var p = pointers[i];
                                    if (p == el.Address) _dynamicTabCache[keyForOffset] = i * 0x8;
                                }
                            }

                            Debug(el, new MutableId(), $"visIgUi:{el.Address:X}");
                            ImGui.TreePop();
                        }

                        if (ImGui.IsItemHovered())
                        {
                            var clientRectCache = el.GetClientRectCache;
                            Graphics.DrawFrame(clientRectCache, Settings.FrameColor, 1);

                            foreach (var element in el.Children)
                            {
                                clientRectCache = element.GetClientRectCache;
                                Graphics.DrawFrame(clientRectCache, Settings.FrameColor, 1);
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        DebugWindow.LogError($"UIHover -> {e}");
                    }
                }

                ImGui.Unindent();
                ImGui.TreePop();
            }

            if (!string.IsNullOrWhiteSpace(_customExpressionInput))
            {
                if (ImGui.TreeNodeEx("Custom expression", ImGuiTreeNodeFlags.DefaultOpen))
                {
                    ImGui.Indent();

                    try
                    {
                        var delegateTask = _compileCache.GetValue(_customExpressionInput,
                            s => Task.Run(() => DelegateCompiler.CompileDelegate<CustomExpression>(s, ScriptOptions, CreateAlc())));
                        if (delegateTask.IsCompletedSuccessfully)
                        {
                            Debug(_evalCustomExpressionEveryFrame
                                    ? delegateTask.Result(GameController, GameController, _storedUiHover, UiHoverWithFallbackItemIcon, Graphics, Graphics)
                                    : _customExpressionObject ??=
                                        delegateTask.Result(GameController, GameController, _storedUiHover, UiHoverWithFallbackItemIcon, Graphics, Graphics),
                                new MutableId(),
                                $"customExpr.{_customExpressionInput}");
                        }
                        else if (delegateTask.IsFaulted)
                        {
                            using (ImGuiHelpers.UseStyleColor(ImGuiCol.Text, Settings.ErrorColor.Value.ToImguiVec4()))
                                ImGui.TextUnformatted($"Compilation failed: {delegateTask.Exception}");
                        }
                        else
                        {
                            ImGui.Text("Loading...");
                        }
                    }
                    catch (Exception ex)
                    {
                        LogError($"Error in custom expression handler: {ex}");
                    }

                    ImGui.Unindent();
                    ImGui.TreePop();
                }
            }

            foreach (var customExpression in Settings.CustomExpressions.Content)
            {
                if (ImGui.TreeNodeEx($"{customExpression.Expression.Value.Replace("%", "").Replace("#", "")}"))
                {
                    ImGui.Indent();

                    try
                    {
                        var delegateTask = _compileCache.GetValue(customExpression.Expression.Value,
                            s => Task.Run(() => DelegateCompiler.CompileDelegate<CustomExpression>(s, ScriptOptions, CreateAlc())));
                        if (delegateTask.IsCompletedSuccessfully)
                        {
                            Debug(customExpression.EvaluateEveryFrame
                                    ? delegateTask.Result(GameController, GameController, _storedUiHover, UiHoverWithFallbackItemIcon, Graphics, Graphics)
                                    : customExpression.EvaluatedObject ??=
                                        delegateTask.Result(GameController, GameController, _storedUiHover, UiHoverWithFallbackItemIcon, Graphics, Graphics),
                                new MutableId(),
                                $"customExpr.{customExpression.Expression.Value}");
                        }
                        else if (delegateTask.IsFaulted)
                        {
                            using (ImGuiHelpers.UseStyleColor(ImGuiCol.Text, Settings.ErrorColor.Value.ToImguiVec4()))
                                ImGui.TextUnformatted($"Compilation failed: {delegateTask.Exception}");
                        }
                        else
                        {
                            ImGui.Text("Loading...");
                        }
                    }
                    catch (Exception ex)
                    {
                        LogError($"Error in custom expression handler: {ex}");
                    }

                    ImGui.Unindent();
                    ImGui.TreePop();
                }
            }


            if (_debugEntities.Count > 0)
            {
                var camera = GameController.IngameState.Camera;
                var hoverIndex = -1;
                DebugCollection(_debugEntities, new MutableId(), "Entities", "Entities", true, (i, e) => { hoverIndex = i; });
                var screenRect = GameController.Window.GetWindowRectangleTimeCache with { Location = SharpDX.Vector2.Zero };

                for (var index = 0; index < _debugEntities.Count; index++)
                {
                    if (index == hoverIndex) continue;
                    DrawEntityPin(index, false);
                }

                if (hoverIndex >= 0)
                {
                    DrawEntityPin(hoverIndex, true);
                }

                void DrawEntityPin(int index, bool isHovered)
                {
                    var entity = _debugEntities[index];
                    var entityPosNum = entity.GridPosNum;
                    var worldWithTerrainHeight = GameController.IngameState.Data.ToWorldWithTerrainHeight(entityPosNum);
                    var screenPosPinBottom = camera.WorldToScreen(worldWithTerrainHeight);
                    var isValid = entity.IsValid;
                    var pinSizes = Settings.PinDisplay.PinSizes;
                    var pinColors = Settings.PinDisplay.Colors;

                    if (isHovered)
                        Graphics.DrawLineInWorld(GameController.Player.GridPosNum, entityPosNum, 2f, pinColors.PinHovered.Value);

                    if (Settings.PinDisplay.ShowOnMap)
                        Graphics.DrawTextWithBackground($"{index}", Graphics.GridToMap(entityPosNum, entityPosNum), SharpDX.Color.White, SharpDX.Color.Black);

                    if (!screenRect.Inflated(50, 50).Contains(screenPosPinBottom))
                        return;

                    var textBackgroundColor = Color.Black;
                    var sizeFactor = isHovered ? pinSizes.PinHoveredExpansionFactor.Value : 1;
                    var pinBottom = pinSizes.PinBottom.Value * sizeFactor;
                    var pinStalk = pinSizes.PinStalk.Value * sizeFactor;
                    var pinTopSize = pinSizes.PinTopScale.Value * sizeFactor;
                    var pinBottomColor = isHovered
                        ? pinColors.PinHovered.Value
                        : isValid
                            ? pinColors.PinBottom.Value
                            : pinColors.PinEntityInvalid.Value;
                    var pinStalkColor = isHovered
                        ? pinColors.PinHovered.Value
                        : isValid
                            ? pinColors.PinStalk.Value
                            : pinColors.PinEntityInvalid.Value;
                    var pinTopColor = isHovered
                        ? pinColors.PinHovered.Value
                        : isValid
                            ? pinColors.PinBottom.Value
                            : pinColors.PinEntityInvalid.Value;

                    var screenPosPinTop = camera.WorldToScreen(worldWithTerrainHeight with { Z = worldWithTerrainHeight.Z - pinStalk });

                    Graphics.DrawFilledCircleInWorld(worldWithTerrainHeight, pinBottom, pinBottomColor);
                    Graphics.DrawLine(screenPosPinBottom, screenPosPinTop, 2f, pinStalkColor);

                    using (Graphics.SetTextScale(pinTopSize))
                        Graphics.DrawTextWithBackground(
                            $"{index}", screenPosPinTop, pinTopColor with { A = 255 }, FontAlign.Center | FontAlign.VerticalCenter,
                            textBackgroundColor.ToSharpDx());
                }
            }
        }

        ImGui.EndChild();
        ImGui.End();
    }

    private HoverItemIcon UiHoverWithFallbackItemIcon => UIHoverWithFallback?.AsObject<HoverItemIcon>();

    private static AssemblyLoadContext CreateAlc()
    {
        var assemblyLoadContext = new AssemblyLoadContext($"bbb{Guid.NewGuid()}", true);
        assemblyLoadContext.Resolving += (context, name) => name.Name == "ReAgent" ? Assembly.GetExecutingAssembly() : null;
        return assemblyLoadContext;
    }

    private static string GetClipboardText()
    {
        var text = "";
        var staThread = new Thread(() =>
        {
            try
            {
                text = Clipboard.GetText();
            }
            catch
            {
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();
        return text;
    }

    private string GetToStringValue(object o)
    {
        var type = o.GetType();

        var f = _customDisplayCache.GetOrAdd(type, t =>
        {
            var code = _customDisplayCodeStringCache.GetOrAdd(t, tt =>
                Settings.CustomObjectRepresentations.Content
                    .Where(cor => cor.Enabled)
                    .Select(cor =>
                    {
                        var corType = _typeStringToType.GetValue(cor.Type.Value, ts =>
                        {
                            if (string.IsNullOrWhiteSpace(ts))
                            {
                                return null;
                            }

                            return AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType(ts)).FirstOrDefault(x => x != null);
                        });
                        if (corType == null)
                        {
                            return null;
                        }

                        if (corType == tt)
                        {
                            return cor.Code.Value;
                        }

                        return null;
                    }).FirstOrDefault(x => x != null));
            if (string.IsNullOrWhiteSpace(code))
            {
                return _defaultToStringMethodCache.GetValue(t, tt =>
                {
                    var methodInfo = tt.GetMethod("ToString", Type.EmptyTypes);
                    if (methodInfo != null && (methodInfo.Attributes & MethodAttributes.VtableLayoutMask) == 0)
                    {
                        var p = Expression.Parameter(typeof(object));
                        return Expression.Lambda<Func<object, string>>(Expression.Call(Expression.Convert(p, tt), methodInfo), p).Compile();
                    }

                    return _ => null;
                });
            }

            var (func, ex)= _customDisplayPerStringCache.GetValue(t, _ => [])!.GetValue(code, c =>
            {
                try
                {
                    var p = Expression.Parameter(typeof(object));
                    var d = DelegateCompiler.CompileDelegate(typeof(CustomDisplay<>).MakeGenericType(t), c, ScriptOptions, CreateAlc());
                    return Tuple.Create<Func<object, string>, Exception>(Expression.Lambda<Func<object, string>>(Expression.Call(d.Method, Expression.Convert(p, t)), p).Compile(), null);
                }
                catch (Exception ex)
                {
                    return Tuple.Create<Func<object, string>, Exception>(null, ex);
                }
            })!;
            if (ex != null)
            {
                LogError($"ToString() -> {ex}");
                return _ => null;
            }

            return func;
        });

        return f(o);
    }

    private class MutableId : IEquatable<ImmutableId>
    {
        internal readonly Stack<(string, int)> Stack = [];

        public void Push(string s)
        {
            Stack.Push((s,
                Stack.Count == 0
                    ? s.GetHashCode()
                    : HashCode.Combine(Stack.Peek().Item2, s.GetHashCode())));
        }

        public void Pop()
        {
            Stack.Pop();
        }

        public bool Equals(ImmutableId other)
        {
            if (other?.Hash != (Stack.TryPeek(out var ss) ? ss.Item2 : 0))
            {
                return false;
            }

            if (other.Stack.Length != Stack.Count)
            {
                return false;
            }

            var i = 0;
            foreach (var (s, _) in Stack)
            {
                if (s != other.Stack[i++])
                {
                    return false;
                }
            }

            return true;
        }

        public ImmutableId AsImmutable => new ImmutableId(this);

        public override int GetHashCode()
        {
            return Stack.TryPeek(out var s) ? s.Item2 : 0;
        }

        public override string ToString()
        {
            return string.Join("/", Stack.AsEnumerable().Reverse().Select(x => x.Item1));
        }
    }

    private class ImmutableId : IEquatable<ImmutableId>
    {
        internal readonly string[] Stack;
        internal readonly int Hash;

        public ImmutableId(MutableId id)
        {
            Stack = id.Stack.Select(x => x.Item1).ToArray();
            Hash = id.Stack.TryPeek(out var s) ? s.Item2 : 0;
        }

        public bool Equals(ImmutableId other)
        {
            return other?.Hash == Hash && other.Stack.SequenceEqual(Stack) == true;
        }

        public override bool Equals(object obj)
        {
            return (obj is ImmutableId o && Equals(o)) ||
                   (obj is IEquatable<ImmutableId> ie && ie.Equals(this));
        }

        public override int GetHashCode() => Hash;

        public override string ToString()
        {
            return string.Join("/", Stack.AsEnumerable().Reverse());
        }
    }

    private string ToStringWithHex(object obj, Type type)
    {
        return _showNumbersAsHex && IsNumberType(type) ? (obj as IFormattable)?.ToString("X", CultureInfo.InvariantCulture) ?? obj?.ToString() : obj?.ToString();
    }

    private void Debug(object obj, MutableId id, string idPart, Type type = null, string name = null)
    {
        id.Push(idPart);
        try
        {
            DebugCore(obj, id, type, name);
        }
        catch (Exception ex)
        {
            LogError(ex.ToString());
        }
        finally
        {
            id.Pop();
        }
    }

    private void DebugCore(object obj, MutableId id, Type type = null, string name = null)
    {
        if (obj == null)
        {
            ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), "Null");
            return;
        }

        type ??= obj.GetType();
        if (IsSimpleType(type))
        {
            ImGui.Text("Object: ");
            ImGui.SameLine();
            var propertyVal = ToStringWithHex(obj, type);
            CopyableTextButton(propertyVal);
        }

        if (Convert.GetTypeCode(obj) == TypeCode.Object)
        {
            try
            {
                if (GetToStringValue(obj) is { } toString)
                {
                    if (Settings.HideAddresses && obj is RemoteMemoryObject rmo)
                    {
                        toString = toString.Replace($"{rmo.Address:X}", $"{rmo.GetAddress(Settings.HideAddresses):X}");
                    }

                    ImGui.TextColored(Color.Orange.ToImguiVec4(), toString);
                    ImGui.SameLine();
                }

                CopyableTextButton(obj.GetType().FullName);
            }
            catch (Exception ex)
            {
                LogError($"ToString() -> {ex}");
                ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), "ToString(): <exception thrown>");
            }
        }

        if (type.BaseType == typeof(MulticastDelegate) && type.GenericTypeArguments.Length == 1)
        {
            ImGui.TextColored(Color.Lime.ToImguiVec4(), type.GetMethod("Invoke")?.Invoke(obj, null).ToString());

            return;
        }

        //IEnumerable from start
        if (obj is IEnumerable enumerable)
        {
            var collection = enumerable as ICollection ?? (enumerable as IReadOnlyCollection<object>)?.ToList();
            if (collection == null)
                return;

            var strId = $"{name} ##{type.FullName}";
            DebugCollection(collection, id, name ?? "object", strId, false);

            return;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
        {
            var key = type.GetProperty("Key").GetValue(obj, null);
            var value = type.GetProperty("Value").GetValue(obj, null);
            var valueType = value?.GetType();

            if (valueType != null && IsEnumerable(valueType))
            {
                var count = valueType.GetProperty("Count")?.GetValue(value, null);

                if (TreeNode($"{key} {count}", value))
                {
                    Debug(value, id, "KVP.Value");
                    ImGui.TreePop();
                }
            }
        }

        var isMemoryObject = obj as RemoteMemoryObject;

        if (isMemoryObject is { Address: 0 })
        {
            ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), "Address 0. Cant read this object.");
            return;
        }

        ImGui.Indent();
        var objectFilter = _objectSearchValues.GetValueOrDefault(id) ?? "";
        ImGui.BeginTabBar("Tabs");

        if (ImGui.BeginTabItem("Properties"))
        {
            DebugObjectProperties(obj, id, type, objectFilter);

            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Fields"))
        {
            DebugObjectFields(obj, id, type, objectFilter);
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("Methods"))
        {
            DebugObjectMethods(obj, id, type, objectFilter);

            ImGui.EndTabItem();
        }

        if (isMemoryObject != null && ImGui.BeginTabItem("Dynamic"))
        {
            var remoteMemoryObject = (RemoteMemoryObject)obj;
            ImGui.TextColored(Color.GreenYellow.ToImguiVec4(), "Address: ");
            if (ImGui.IsItemClicked()) ImGui.SetClipboardText(remoteMemoryObject.Address.ToString());

            ImGui.SameLine();
            CopyableTextButton($"{remoteMemoryObject.GetAddress(Settings.HideAddresses):X}", $"{remoteMemoryObject.Address:X}");
            ImGui.EndTabItem();

            var key = remoteMemoryObject switch
            {
                Entity e => $"{e.Address}{e.Id}{e.Path}",
                Element e => $"{e.Address}{e.GetHashCode()}",
                _ => null
            };
            if (key != null)
            {
                if (!_dynamicTabCache.TryGetValue(key, out var cachedValue))
                {
                    if (GetDynamicTabObject(remoteMemoryObject, out cachedValue) && cachedValue != null)
                    {
                        _dynamicTabCache[key] = cachedValue;
                    }
                }

                if (cachedValue != null)
                {
                    id.Push("dynamic");
                    try
                    {
                        DebugObjectProperties(cachedValue, id, cachedValue.GetType(), objectFilter);
                    }
                    finally
                    {
                        id.Pop();
                    }
                }
            }

            if (remoteMemoryObject is Element el)
            {
                if (ImGui.Button("Log visual tree"))
                {
                    object GetLogObject(Element e)
                    {
                        return new
                        {
                            pos = e.GetClientRectCache,
                            text = e.Text,
                            children = e.Children.Select(GetLogObject).ToList(),
                            ent = e.Entity switch { { Address: 0 } => null, var o => o?.Metadata },
                        };
                    }

                    Task.Run(() =>
                    {
                        var o = GetLogObject(el);
                        DebugWindow.LogMsg(JsonSerializer.Serialize(o));
                    });
                }
            }
        }

        ImGui.PushItemWidth(0);
        ImGui.PushStyleColor(ImGuiCol.Tab, ImGui.GetColorU32(ImGuiCol.WindowBg));
        ImGui.PushStyleColor(ImGuiCol.TabHovered, ImGui.GetColorU32(ImGuiCol.WindowBg));
        ImGui.TabItemButton("##emptybutton");
        ImGui.PopStyleColor(2);
        ImGui.PopItemWidth();
        ImGui.EndTabBar();

        var oldPos = ImGui.GetCursorPos();
        ImGui.SameLine(0, 0);
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - 1);
        if (ImGui.InputTextWithHint("##objFilterEdit", "Filter", ref objectFilter, 200))
        {
            if (objectFilter.Length > 0)
            {
                _objectSearchValues[id.AsImmutable] = objectFilter;
            }
            else
            {
                _objectSearchValues.Remove(id);
            }
        }

        ImGui.SetCursorPos(oldPos);
        ImGui.Unindent();
    }

    private void DebugObjectFields(object obj, MutableId id, Type type, string filter)
    {
        var fields = type.GetFields(Flags)
            .Where(x => string.IsNullOrEmpty(filter) || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));

        foreach (var field in fields)
        {
            var fieldValue = field.GetValue(obj);

            if (IsSimpleType(field.FieldType))
            {
                ImGui.Text($"{field.Name}: ");
                ImGui.SameLine();
                CopyableTextButton($"{ToStringWithHex(fieldValue, field.FieldType)}");
            }
            else if (TreeNode($"{field.Name} {type.FullName}", fieldValue))
            {
                Debug(fieldValue, id, $"Field.{field.Name}.{type.FullName}");
                ImGui.TreePop();
            }
        }
    }

    private static List<Type> CoreRmoType = typeof(RemoteMemoryObject).Assembly.GetTypes().Where(x => x.IsAssignableTo(typeof(RemoteMemoryObject))).ToList();

    private void DebugObjectProperties(object obj, MutableId id, Type type, string filter)
    {
        if (obj is RemoteMemoryObject asMemoryObject)
        {
            if (ImGui.TreeNode($"Cast to another type##{id}_cast"))
            {
                var castValueOriginal = _objectCastValues.GetValueOrDefault(id) ?? "";
                var castValue = castValueOriginal;
                var castType = _objectCastTypes.GetOrAdd(id, s => null);
                if (ImGuiHelpers.SearchCombobox($"{id}_searchType", ref castValue, ref castType, CoreRmoType,
                        (t, f) => t.ToString().Contains(f, StringComparison.OrdinalIgnoreCase),
                        t => t.ToString()))
                {
                    _objectCastTypes[id.AsImmutable] = castType;
                    _objectCastValues[id.AsImmutable] = castValue;
                }
                else if (castValue != castValueOriginal)
                {
                    _objectCastValues[id.AsImmutable] = castValue;
                }

                if (castType != null)
                {
                    if (ImGui.Button("Clear cast"))
                    {
                        _objectCastTypes.Remove(id.AsImmutable);
                        _objectCastValues.Remove(id.AsImmutable);
                        castType = null;
                    }
                }

                if (castType != null)
                {
                    var castObject = asMemoryObject.GetType().GetMethod("AsObject")?.MakeGenericMethod(castType).Invoke(asMemoryObject, null) as RemoteMemoryObject;
                    if (castObject != null)
                    {
                        type = castType;
                        obj = castObject;
                        asMemoryObject = castObject;
                    }
                }
                ImGui.TreePop();
            }

            ImGui.Text("Address: ");
            ImGui.SameLine();
            CopyableTextButton($"{asMemoryObject.GetAddress(Settings.HideAddresses):X}", $"{asMemoryObject.Address:X}");

            if (asMemoryObject is Component asComponent)
            {
                ImGui.Text("OwnerAddress: ");
                ImGui.SameLine();
                CopyableTextButton($"{(Settings.HideAddresses ? 0xDEADBEEF : asComponent.OwnerAddress):X}", $"{asComponent.OwnerAddress:X}");
            }

            switch (asMemoryObject)
            {
                case Entity e:
                    if (e.CacheComp != null && ImGui.TreeNode($"Components: {e.CacheComp.Count}###__Components"))
                    {
                        foreach (var component in e.CacheComp)
                        {
                            var compFullName = typeof(Positioned).AssemblyQualifiedName.Replace(nameof(Positioned), component.Key);
                            var componentType = Type.GetType(compFullName);

                            if (componentType == null)
                            {
                                ImGui.Text($"{component.Key}: Not implemented.");
                                ImGui.SameLine();
                                CopyableTextButton($"{component.Value:X}");

                                continue;
                            }

                            if (!_genericMethodCache.TryGetValue(component.Key, out var generic))
                            {
                                generic = GetComponentMethod.MakeGenericMethod(componentType);
                                _genericMethodCache[component.Key] = generic;
                            }

                            var g = generic.Invoke(e, null);

                            var nodeOpen = TreeNode(component.Key, g);
                            ImGui.SameLine();
                            CopyableTextButton($"{component.Value:X}");
                            if (nodeOpen)
                            {
                                Debug(g, id, $"component.{component.Key}");
                                ImGui.TreePop();
                            }
                        }

                        ImGui.TreePop();
                    }

                    if (e.HasComponent<Base>())
                    {
                        if (ImGui.TreeNode("Item info###__Base"))
                        {
                            var BIT = GameController.Files.BaseItemTypes.Translate(e.Path);
                            Debug(BIT, id, "itemInfo");
                            ImGui.TreePop();
                        }
                    }

                    if (e.HashComponents is { Count: > 0 } hashComponents && hashComponents.Keys.Any(x => HashComponentMap.ContainsKey(x)))
                    {
                        if (ImGui.TreeNode("Hash components"))
                        {
                            foreach (var (hashComponentType, hashComponentPtr) in hashComponents)
                            {
                                if (HashComponentMap.TryGetValue(hashComponentType, out var data))
                                {
                                    var component = data.Item2(hashComponentPtr);
                                    if (TreeNode(data.Item1, component))
                                    {
                                        Debug(component, id, $"hashComponent.{data.Item1}");
                                        ImGui.TreePop();
                                    }
                                }
                            }
                            ImGui.TreePop();
                        }
                    }

                    break;
            }
        }

        var properties = type.GetAllProperties()
            .Where(x => x.GetIndexParameters().Length == 0)
            .Where(x => string.IsNullOrEmpty(filter) || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.PropertyType.GetInterface("IEnumerable") != null)
            .ThenBy(x => x.Name);

        foreach (var property in properties.ExceptBy(IgnoredProperties, x => (x.DeclaringType, x.Name)))
        {
            var propertyName = property.Name;
            ImGui.PushID(propertyName);
            try
            {
                var propertyType = property.PropertyType;
                var isSimpleType = IsSimpleType(propertyType);
                var propertyValue = property.GetValue(obj);
                var collection = propertyValue as ICollection;

                if (!isSimpleType && collection == null && IsEnumerable(propertyType))
                {
                    continue;
                }

                if (_showExtendedInfo)
                {
                    ImGui.Text(property.DeclaringType?.FullName ?? "");
                    ImGui.SameLine();
                }

                if (Settings.ShowObsoleteIndicator && property.GetCustomAttribute<ObsoleteAttribute>() != null)
                {
                    ImGui.TextColored(Color.Yellow.ToImguiVec4(), "[Obsolete]");
                    ImGui.SameLine();
                }

                if (propertyValue == null)
                {
                    ImGui.Text($"{propertyName}: ");
                    ImGui.SameLine();
                    ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), "Null");
                    continue;
                }

                //Draw primitives
                if (isSimpleType)
                {
                    ImGui.Text($"{propertyName}: ");
                    ImGui.SameLine();
                    var propertyVal = propertyName == "Address" ? ((long)propertyValue).ToString("X") : ToStringWithHex(propertyValue, propertyType);
                    CopyableTextButton(propertyVal);
                }
                else if (collection != null)
                {
                    var strId = $"{propertyName} ##{property.DeclaringType.FullName}";
                    DebugCollection(collection, id, propertyName, strId, true);
                }
                //Debug others objects
                else if (propertyName.Equals("Value"))
                {
                    Debug(propertyValue, id, "property.Value");
                }
                else
                {
                    string name;
                    var propertyId = $"{propertyName}.{property.DeclaringType.FullName}";
                    if (propertyValue is RemoteMemoryObject rmo)
                        name = $"{propertyName} [{rmo.GetAddress(Settings.HideAddresses):X}]###{propertyId}";
                    else
                        name = $"{propertyName} ###{propertyId}";
                    if (ColoredTreeNode(name, propertyValue switch
                        {
                            Element { IsValid: false } => Color.DarkRed,
                            Element { IsVisible: true } => Color.Green,
                            _ => Color.White
                        }, propertyValue, out var isHovered))
                    {
                        Debug(propertyValue, id, $"property.{propertyId}");
                        ImGui.TreePop();
                    }

                    if (propertyValue is Element { Width: > 0, Height: > 0 } e && isHovered)
                    {
                        Graphics.DrawFrame(e.GetClientRectCache, Settings.FrameColor, 2);
                    }
                }
            }
            catch (Exception e)
            {
                ImGui.Text($"{propertyName}: ");
                ImGui.SameLine();
                ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), "<exception thrown>");
                LogError($"{propertyName} -> {e}");
            }
            finally
            {
                ImGui.PopID();
            }
        }
    }

    private void DebugCollection(ICollection collection, MutableId id, string propertyName, string structId, bool treeNode, Action<int, object> hoverAction = null)
    {
        id.Push($"collection.{propertyName}");
        try
        {
            if (collection.Count > 0)
            {
                DebugCollectionCore(collection, id, structId, treeNode, hoverAction);
            }
            else
            {
                float spacing = ImGui.GetStyle().IndentSpacing;
                ImGui.Dummy(new Vector2(spacing, 1));
                ImGui.SameLine(0, 0);
                ImGui.TextColored(Color.Red.ToImguiVec4(), $"{propertyName} [Empty]");
            }
        }
        finally
        {
            id.Pop();
        }
    }

    private void DebugCollectionCore(ICollection collection, MutableId id, string structId, bool treeNode, Action<int, object> hoverAction = null)
    {
        var type = collection.GetType();
        ImGui.TextColored(Color.OrangeRed.ToImguiVec4(), $"[{collection.Count}]");

        var isElementEnumerable = type.GenericTypeArguments.Length == 1 &&
                                  (type.GenericTypeArguments[0] == typeof(Element) ||
                                   type.GenericTypeArguments[0].IsSubclassOf(typeof(Element)));

        if (isElementEnumerable)
        {
            if (ImGui.IsItemHovered())
            {
                var index = 0;

foreach (var el in collection)
                    {
                        if (el is Element e)
                        {
                            var clientRectCache = e.GetClientRectCache;
                            Graphics.DrawFrame(clientRectCache, Settings.FrameColor, 1);
                            Graphics.DrawText(index.ToString(), clientRectCache.Center.ToVector2Num());
                            index++;
                        }
                    }
            }
        }

        if (treeNode)
        {
            ImGui.SameLine();
        }

        if (!treeNode || ImGui.TreeNodeEx(structId))
        {
            var skip = _collectionSkipValues.GetValueOrDefault(id);
            if (ImGui.InputInt("Skip", ref skip, 1, 100))
            {
                if (skip != 0)
                {
                    _collectionSkipValues[id.AsImmutable] = skip;
                }
                else
                {
                    _collectionSkipValues.Remove(id);
                }
            }

            var search = _collectionSearchValues.GetValueOrDefault(id) ?? "";
            ImGui.SameLine();
            if (ImGui.InputTextWithHint("##filter", "Filter", ref search, 200))
            {
                if (search.Length > 0)
                {
                    _collectionSearchValues[id.AsImmutable] = search;
                }
                else
                {
                    _collectionSearchValues.Remove(id);
                }
            }

            foreach (var (item, index) in collection
                         .Cast<object>()
                         .Select((x, i) => (x, i))
                         .Where(x => string.IsNullOrEmpty(search) ||
                                     $"[{x.i}] {ToStringSafe(x.x)}"?.Contains(search, StringComparison.InvariantCultureIgnoreCase) == true)
                         .Skip(skip)
                         .Take(Settings.LimitForCollections))
            {
                if (item == null)
                {
                    ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), "Null");
                    continue;
                }

                var colType = item.GetType();
                var colName = item switch
                {
                    Entity e => e.Path,
                    Inventory e => $"{e.InvType} Count: ({e.ItemCount}) Box:{e.TotalBoxesInInventoryRow}",
                    Element { Text.Length: > 0 } e => $"{e.Text}",
                    Element => $"{colType.Name}",
                    _ => $"{colType.Name}"
                };

                if (IsSimpleType(colType))
                    CopyableTextButton(ToStringWithHex(item, colType));
                else
                {
                    Element element = null;

                    if (isElementEnumerable)
                    {
                        element = item as Element;

                        //  colName += $" ({element.ChildCount})";
                        ImGui.Text($" ({element.ChildCount})");
                        ImGui.SameLine();
                    }
                    else
                    {
                        var methodInfo = colType.GetMethod("ToString", Type.EmptyTypes);

                        if (methodInfo != null &&
                            (methodInfo.Attributes & MethodAttributes.VtableLayoutMask) == 0)
                        {
                            try
                            {
                                if (methodInfo?.Invoke(item, null) is string toString)
                                {
                                    if (Settings.HideAddresses && item is RemoteMemoryObject itemRmo)
                                    {
                                        toString = toString.Replace($"{itemRmo.Address:X}", $"{itemRmo.GetAddress(Settings.HideAddresses):X}");
                                    }

                                    colName = toString;
                                }
                            }
                            catch (Exception ex)
                            {
                                LogError($"ToString() -> {ex}");
                                colName = $"{colName}: ToString(): <exception thrown>";
                            }
                        }
                    }

                    if (item is RemoteMemoryObject rmo && !colName.Contains($"{rmo.GetAddress(Settings.HideAddresses):X}"))
                    {
                        colName += $" [{rmo.GetAddress(Settings.HideAddresses):X}]";
                    }

                    if (ColoredTreeNode($"[{index}] {colName} ###{index},{item.GetType().Name}", item switch
                        {
                            Element { IsValid: false } => Color.DarkRed,
                            Element { IsVisible: true } => Color.Green,
                            _ => Color.White
                        }, item, out var isHovered))
                    {
                        Debug(item, id, $"item.{index}", colType);
                        ImGui.TreePop();
                    }

                    if (isHovered)
                    {
                        if (element is { Width: > 0, Height: > 0 })
                        {
                            Graphics.DrawFrame(element.GetClientRectCache, Settings.FrameColor, 2);
                        }

                        hoverAction?.Invoke(index, item);
                    }
                }
            }

            if (treeNode)
            {
                ImGui.TreePop();
            }
        }
    }

    private void DebugObjectMethods(object obj, MutableId id, Type type, string filter)
    {
        var methods = type.GetAllMethods()
            .Where(x => !x.IsGenericMethodDefinition && !x.IsSpecialName && !x.Name.Contains('<'))
            .Where(x => string.IsNullOrEmpty(filter) || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Except(ExcludedMethods)
            .OrderBy(x => x.Name);

        foreach (var method in methods)
        {
            try
            {
                var methodId = $"{method.Name} {method.DeclaringType.AssemblyQualifiedName} {string.Join(";", method.GetParameters().Select(x => x.ParameterType.AssemblyQualifiedName))}";
                ImGui.PushID(methodId);

                ImGui.Text($"{method.DeclaringType.FullName}:{method.Name}(");
                ImGui.SameLine(0, 0);
                var canCall = true;
                foreach (var parameter in method.GetParameters())
                {
                    var text = $"{parameter.ParameterType.Name} {parameter.Name}, ";
                    if (!(parameter.ParameterType == typeof(string) ||
                          parameter.ParameterType == typeof(float) ||
                          parameter.ParameterType == typeof(double) ||
                          parameter.ParameterType == typeof(int) ||
                          parameter.ParameterType == typeof(uint) ||
                          parameter.ParameterType == typeof(long) ||
                          parameter.ParameterType == typeof(ulong) ||
                          parameter.ParameterType == typeof(byte) ||
                          parameter.ParameterType == typeof(short)))
                    {
                        canCall = false;
                        ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), text);
                    }
                    else
                    {
                        ImGui.Text(text);
                    }

                    ImGui.SameLine(0, 0);
                }

                ImGui.Text($") -> {method.ReturnType.Name}");
                if (canCall)
                {
                    _methodParameterInvokeValues.TryGetValue(obj, out var paramDict);
                    paramDict ??= new Dictionary<MethodInfo, ParamsAndResult>();
                    _methodParameterInvokeValues.AddOrUpdate(obj, paramDict);
                    if (!paramDict.TryGetValue(method, out var paramList))
                    {
                        paramDict[method] = paramList = new ParamsAndResult([], null, false);
                    }

                    paramList.Params.Resize(method.GetParameters().Length, "");
                    for (var i = 0; i < method.GetParameters().Length; i++)
                    {
                        var parameter = method.GetParameters()[i];
                        var str = paramList.Params[i];
                        if (ImGui.InputText(parameter.Name, ref str, 200))
                        {
                            paramList.Params[i] = str;
                        }
                    }

                    object[] converted = null;
                    try
                    {
                        converted = paramList.Params.Zip(method.GetParameters(), (s, param) => Convert.ChangeType(s, param.ParameterType)).ToArray();
                    }
                    catch
                    {
                    }

                    ImGui.BeginDisabled(converted == null);
                    if (!method.GetParameters().Any())
                    {
                        ImGui.SameLine();
                    }

                    if (ImGui.Button("Invoke"))
                    {
                        try
                        {
                            paramList = paramList with { Result = method.Invoke(obj, converted), WasCalled = true };
                            paramDict[method] = paramList;
                        }
                        catch (Exception ex)
                        {
                            LogError($"Invoke() -> {ex}");
                        }
                    }

                    ImGui.EndDisabled();
                    if (paramList.WasCalled && TreeNode("Result", paramList.Result))
                    {
                        Debug(paramList.Result, id, $"method.{methodId}");
                        ImGui.TreePop();
                    }
                }

                ImGui.PopID();
            }
            catch (Exception e)
            {
                ImGui.Text($"{method.Name}: ");
                ImGui.SameLine();
                ImGui.TextColored(Settings.ErrorColor.Value.ToImguiVec4(), "<exception thrown>");
                LogError($"{method.Name} -> {e}");
            }
        }
    }

    private static void CopyableTextButton(string text, string copyText = null)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, new ImGuiVector4(1, 0.647f, 0, 1));
        ImGui.PushStyleColor(ImGuiCol.Button, new ImGuiVector4(0, 0, 0, 0));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new ImGuiVector4(0.25f, 0.25f, 0.25f, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new ImGuiVector4(1, 1, 1, 1));

        if (ImGui.SmallButton(text))
        {
            ImGui.SetClipboardText(copyText ?? text);
        }

        ImGui.PopStyleColor(4);
    }

    private bool GetDynamicTabObject(RemoteMemoryObject remoteMemoryObject, out object result)
    {
        switch (remoteMemoryObject)
        {
            case Entity e:
                if (e.GetComponent<Render>() != null)
                {
                    var pos = e.PosNum;
                    var renderComponentBounds = e.GetComponent<Render>().BoundsNum;
                    var toScreen = GameController.IngameState.Camera.WorldToScreen(pos);

                    result = new { Position = pos, ToScreen = toScreen };
                    Graphics.DrawFrame(toScreen,
                        toScreen + new Vector2(renderComponentBounds.X, -renderComponentBounds.Y),
                        Color.Orange.ToSharpDx(), 0, 1, 0);
                    return false;
                }

                result = null;
                return false;
            case Element e:
                var parentOffsets = ScanForElementOffset(e, e.Parent);
                var ingameUiOffsets = ScanForElementOffset(e, GameController.IngameState.IngameUi);
                result = new
                {
                    ParentOffset = string.Join(", ", parentOffsets.Select(x => x.ToHexString())),
                    IngameUiOffset = string.Join(", ", ingameUiOffsets.Select(x => x.ToHexString()))
                };
                return true;
            default:
                result = null;
                return false;
        }
    }

    private static List<int> ScanForElementOffset(Element element, Element parentElement)
    {
        var offsets = new List<int>();
        if (parentElement != null)
        {
            var pointers = element.M.ReadMem<long>(parentElement.Address, 8000);
            var startIndex = 0;
            int index;
            while ((index = Array.IndexOf(pointers, element.Address, startIndex)) != -1)
            {
                offsets.Add(index * 0x8);
                startIndex = index + 1;
            }
        }

        return offsets;
    }

    private string ToStringSafe(object obj)
    {
        try
        {
            return obj == null ? null : GetToStringValue(obj);
        }
        catch (Exception ex)
        {
            LogError($"ToString() -> {ex}");
            return null;
        }
    }
}