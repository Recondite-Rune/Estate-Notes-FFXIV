using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace EstateNotes;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public Dictionary<string, string> Notes { get; set; } = new();
}

public sealed unsafe class Plugin : IDalamudPlugin
{
    // Mist, Lavender Beds, Goblet, Shirogane, Empyreum
    private static readonly Dictionary<uint, string> Districts = new()
    {
        [339] = "Mist", [340] = "Lavender Beds", [341] = "Goblet",
        [641] = "Shirogane", [979] = "Empyreum",
    };

    private readonly IDalamudPluginInterface pi;
    private readonly IAetheryteList aetherytes;
    private readonly IPlayerState player;
    private readonly IAddonLifecycle lifecycle;
    private readonly IContextMenu contextMenu;
    private readonly Configuration config;
    private readonly WindowSystem windows = new("EstateNotes");
    private readonly NoteEditor editor;

    // Rows we've renamed, so we still know what each one originally said
    private readonly Dictionary<nint, (string Original, string Written)> renamed = new();
    private string? hoveredKey;
    private string? tooltip;

    // Read once each time the Teleport window opens, not every frame
    private List<(string District, string? Name, Regex? Address, string Key)>? estates;

    public Plugin(IDalamudPluginInterface pi, IAetheryteList aetherytes, IPlayerState player,
                  IAddonLifecycle lifecycle, IContextMenu contextMenu)
    {
        this.pi = pi;
        this.aetherytes = aetherytes;
        this.player = player;
        this.lifecycle = lifecycle;
        this.contextMenu = contextMenu;
        config = pi.GetPluginConfig() as Configuration ?? new Configuration();

        editor = new NoteEditor(pi, config);
        windows.AddWindow(editor);
        pi.UiBuilder.Draw += windows.Draw;
        pi.UiBuilder.Draw += DrawTooltip;

        lifecycle.RegisterListener(AddonEvent.PreDraw, "Teleport", OnDraw);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "Teleport", OnClose);
        contextMenu.OnMenuOpened += OnMenu;
    }

    public void Dispose()
    {
        contextMenu.OnMenuOpened -= OnMenu;
        lifecycle.UnregisterListener(OnDraw, OnClose);
        pi.UiBuilder.Draw -= windows.Draw;
        pi.UiBuilder.Draw -= DrawTooltip;
        windows.RemoveAllWindows();
    }

    private void OnClose(AddonEvent type, AddonArgs args)
    {
        renamed.Clear();
        estates = null;
        hoveredKey = null;
    }

    private void OnMenu(IMenuOpenedArgs args)
    {
        if (args.AddonName != "Teleport" || hoveredKey is not { } key) return;

        args.AddMenuItem(new MenuItem
        {
            Name = config.Notes.ContainsKey(key) ? "Edit note" : "Add note",
            PrefixChar = 'E',
            OnClicked = _ => editor.Open(key),
        });
    }

    private void OnDraw(AddonEvent type, AddonArgs args)
    {
        var addon = (AtkUnitBase*)args.Addon.Address;
        var mouse = ImGui.GetMousePos() - ImGui.GetMainViewport().Pos;
        hoveredKey = null;
        if (estates == null || estates.Count == 0) estates = LoadEstates();
        Walk(&addon->UldManager, addon->Scale, mouse);
        tooltip = hoveredKey != null ? config.Notes.GetValueOrDefault(hoveredKey) : null;
    }

    private void DrawTooltip()
    {
        if (tooltip == null) return;
        ImGui.SetTooltip(tooltip);
        tooltip = null; // set again next frame if still hovering
    }

    // Look through every visible component (list rows are components)
    private void Walk(AtkUldManager* uld, float scale, Vector2 mouse)
    {
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || !node->IsVisible()) continue;

            if ((ushort)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component == null) continue;

                var key = HandleRow(&component->UldManager);
                if (key != null
                    && mouse.X >= node->ScreenX && mouse.X <= node->ScreenX + node->Width * scale
                    && mouse.Y >= node->ScreenY && mouse.Y <= node->ScreenY + node->Height * scale)
                    hoveredKey = key;

                Walk(&component->UldManager, scale, mouse);
            }
        }
    }

    // If this component is an estate row, apply its note and return its key
    private string? HandleRow(AtkUldManager* uld)
    {
        var texts = new List<(nint Node, string Text)>();
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || node->Type != NodeType.Text) continue;

            var text = ((AtkTextNode*)node)->NodeText.ToString();
            // If the text is still what we wrote, use the game's original
            if (renamed.TryGetValue((nint)node, out var r) && r.Written == text)
                text = r.Original;
            texts.Add(((nint)node, text));
        }

        foreach (var e in estates!)
        {
            if (!texts.Exists(t => t.Text.Contains(e.District))) continue;

            var row = texts.FindIndex(t => e.Address != null
                ? e.Address.IsMatch(t.Text)
                : t.Text == e.Name);
            if (row < 0) continue;

            Rename(texts[row].Node, texts[row].Text, config.Notes.GetValueOrDefault(e.Key));
            return e.Key;
        }

        return null;
    }

    private List<(string, string?, Regex?, string)> LoadEstates()
    {
        var list = new List<(string, string?, Regex?, string)>();
        var count = aetherytes.Length;
        for (var i = 0; i < count; i++)
        {
            var e = aetherytes[i];
            if (e == null || !Districts.TryGetValue(e.TerritoryId, out var district)) continue;

            if (e.IsSharedHouse)
                list.Add((district, null,
                    new Regex($@"Plot {e.Plot}, {e.Ward}(st|nd|rd|th)"),
                    $"shared:{e.TerritoryId}:{e.Ward}:{e.Plot}"));
            else
                list.Add((district,
                    e.IsApartment ? "Apartment" : e.AetheryteData.Value.PlaceName.Value.Name.ToString(),
                    null,
                    $"own:{player.ContentId}:{e.TerritoryId}:{e.AetheryteId}:{e.SubIndex}"));
        }
        return list;
    }

    private void Rename(nint address, string original, string? note)
    {
        var node = (AtkTextNode*)address;
        var current = node->NodeText.ToString();

        if (note != null)
        {
            if (current != note) node->SetText(note);
            // Read it back so the comparison next frame matches exactly
            renamed[address] = (original, node->NodeText.ToString());
        }
        else if (renamed.Remove(address, out var r) && r.Written == current)
        {
            node->SetText(original);
        }
    }
}

internal sealed class NoteEditor : Window
{
    private readonly IDalamudPluginInterface pi;
    private readonly Configuration config;
    private string key = "";
    private string text = "";
    private bool focus;

    public NoteEditor(IDalamudPluginInterface pi, Configuration config)
        : base("Estate Note###EstateNoteEditor", ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.pi = pi;
        this.config = config;
    }

    public void Open(string newKey)
    {
        key = newKey;
        text = config.Notes.GetValueOrDefault(key, "");
        Position = ImGui.GetMousePos();
        PositionCondition = ImGuiCond.Appearing;
        focus = true;
        IsOpen = true;
    }

    public override void Draw()
    {
        if (focus) ImGui.SetKeyboardFocusHere();
        focus = false;

        ImGui.SetNextItemWidth(260);
        var enter = ImGui.InputTextWithHint("##note", "Leave empty to remove", ref text, 100,
                                            ImGuiInputTextFlags.EnterReturnsTrue);
        if (ImGui.Button("Save") || enter)
        {
            if (string.IsNullOrWhiteSpace(text)) config.Notes.Remove(key);
            else config.Notes[key] = text.Trim();
            pi.SavePluginConfig(config);
            IsOpen = false;
        }
    }
}
