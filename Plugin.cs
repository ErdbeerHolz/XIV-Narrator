using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Speech.Synthesis;
using System.Text.RegularExpressions;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace XivNarrator;

public class Config : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Enabled = true, Npc = true, Cutscenes = true, Battle = false;
    public bool UseAi = true, SayName = false, VaryVoices = true, StopOnClose = true;
    public int Rate = 0, Volume = 90;
    public string Voice = "";
    public HashSet<XivChatType> Channels = new();
}

public sealed unsafe class Plugin : IDalamudPlugin
{
    private static readonly XivChatType[] Choices =
    {
        XivChatType.Say, XivChatType.Yell, XivChatType.Shout, XivChatType.TellIncoming,
        XivChatType.Party, XivChatType.CrossParty, XivChatType.Alliance, XivChatType.FreeCompany,
        XivChatType.NoviceNetwork, XivChatType.CustomEmote, XivChatType.StandardEmote,
        XivChatType.Ls1, XivChatType.Ls2, XivChatType.Ls3, XivChatType.Ls4,
        XivChatType.Ls5, XivChatType.Ls6, XivChatType.Ls7, XivChatType.Ls8,
        XivChatType.CrossLinkShell1, XivChatType.CrossLinkShell2, XivChatType.CrossLinkShell3,
        XivChatType.CrossLinkShell4, XivChatType.CrossLinkShell5, XivChatType.CrossLinkShell6,
        XivChatType.CrossLinkShell7, XivChatType.CrossLinkShell8,
    };

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IChatGui chat;
    private readonly IGameGui gui;
    private readonly IFramework framework;
    private readonly ICondition condition;
    private readonly Config cfg;
    private readonly SpeechSynthesizer synth = new();
    private readonly string[] voices;
    private readonly Dictionary<string, string> last = new();
    private readonly AiVoice ai;
    private bool open;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IChatGui chat,
        IGameGui gui, IFramework framework, ICondition condition)
    {
        this.pi = pi; this.commands = commands; this.chat = chat;
        this.gui = gui; this.framework = framework; this.condition = condition;
        cfg = pi.GetPluginConfig() as Config ?? new Config();
        synth.SetOutputToDefaultAudioDevice();
        ai = new AiVoice(pi.ConfigDirectory.FullName);
        voices = synth.GetInstalledVoices()
            .Where(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en")
            .Select(v => v.VoiceInfo.Name).ToArray();

        commands.AddHandler("/narrator", new CommandInfo(OnCommand)
        { HelpMessage = "Settings. '/narrator stop' or '/narrator toggle'." });
        chat.ChatMessage += OnChat;
        framework.Update += OnUpdate;
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.OpenConfigUi += Open;
        pi.UiBuilder.OpenMainUi += Open;
    }

    public void Dispose()
    {
        commands.RemoveHandler("/narrator");
        chat.ChatMessage -= OnChat;
        framework.Update -= OnUpdate;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenConfigUi -= Open;
        pi.UiBuilder.OpenMainUi -= Open;
        StopAll();
        ai.Dispose();
        synth.Dispose();
    }

    private void Open() => open = true;

    private void StopAll()
    {
        synth.SpeakAsyncCancelAll();
        ai.Stop();
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "stop": StopAll(); break;
            case "toggle":
                cfg.Enabled = !cfg.Enabled;
                StopAll();
                pi.SavePluginConfig(cfg);
                chat.Print($"Narrator {(cfg.Enabled ? "on" : "off")}.");
                break;
            default: open = !open; break;
        }
    }

    private void OnUpdate(IFramework _)
    {
        var cutscene = condition[ConditionFlag.WatchingCutscene] || condition[ConditionFlag.WatchingCutscene78];
        Watch("Talk", cutscene ? cfg.Cutscenes : cfg.Npc, 2, 3);
        Watch("_BattleTalk", cfg.Battle, 4, 6);
        Watch("TalkSubtitle", cfg.Cutscenes, 0, 2, 3, 4);
    }

    // nameId 0 means the window has no speaker name.
    private void Watch(string window, bool wanted, uint nameId, params uint[] textIds)
    {
        var addon = (AtkUnitBase*)gui.GetAddonByName(window).Address;
        var text = "";
        if (addon != null && addon->IsVisible)
            foreach (var id in textIds)
                if ((text = Read(addon, id)).Length > 0) break;

        var previous = last.GetValueOrDefault(window, "");
        if (text == previous) return;
        last[window] = text;

        if (!cfg.Enabled || !wanted) return;
        if (text.Length == 0)
        {
            if (cfg.StopOnClose && window == "Talk") StopAll();
            return;
        }
        var name = nameId == 0 ? "" : Read(addon, nameId);
        StopAll(); // a new line replaces the old one
        Speak(name, text);
    }

    private static string Read(AtkUnitBase* addon, uint id)
    {
        var node = addon->GetTextNodeById(id);
        if (node == null || !node->AtkResNode.IsVisible()) return "";
        return Clean(SeString.Parse(node->NodeText.AsSpan()).TextValue);
    }

    private void OnChat(IHandleableChatMessage m)
    {
        if (!cfg.Enabled || !cfg.Channels.Contains(m.LogKind)) return;
        Speak(Clean(m.Sender.TextValue), Clean(m.Message.TextValue), true);
    }

    private static string Clean(string s)
    {
        s = Regex.Replace(s, "[\uE000-\uF8FF\u00AD]", ""); // game icons, soft hyphens
        s = Regex.Replace(s, @"https?://\S+", "link");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private void Speak(string name, string text, bool isChat = false)
    {
        if (!text.Any(char.IsLetterOrDigit)) return;
        var voice = cfg.Voice;
        if (cfg.VaryVoices && name.Length > 0 && voices.Length > 0)
            voice = voices[name.Aggregate(0u, (h, c) => h * 31 + c) % (uint)voices.Length];
        if (name.Length > 0 && (isChat || cfg.SayName)) text = $"{name} says: {text}";

        if (cfg.UseAi && ai.Ready)
        {
            ai.Say(text, cfg.Rate, cfg.Volume);
            return;
        }

        var prompt = new PromptBuilder(new CultureInfo("en-US"));
        var useVoice = voices.Contains(voice);
        if (useVoice) prompt.StartVoice(voice);
        prompt.AppendText(text);
        if (useVoice) prompt.EndVoice();
        synth.Rate = cfg.Rate;
        synth.Volume = cfg.Volume;
        synth.SpeakAsync(prompt);
    }

    private void Draw()
    {
        if (!open) return;
        ImGui.SetNextWindowSize(new Vector2(420, 540), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("XIV Narrator", ref open))
        {
            var changed = ImGui.Checkbox("Enabled", ref cfg.Enabled);
            ImGui.Separator();
            changed |= ImGui.Checkbox("NPC dialogue", ref cfg.Npc);
            changed |= ImGui.Checkbox("Cutscenes and subtitles", ref cfg.Cutscenes);
            changed |= ImGui.Checkbox("Battle dialogue", ref cfg.Battle);
            ImGui.Separator();
            changed |= ImGui.Checkbox("Use AI narrator voice", ref cfg.UseAi);
            if (!ai.Ready && ImGui.Button("Download AI narrator")) ai.Install();
            if (ai.Status.Length > 0) ImGui.TextWrapped(ai.Status);
            ImGui.TextDisabled("Voice options below apply to Windows voices only.");
            changed |= ImGui.Checkbox("Say NPC names", ref cfg.SayName);
            changed |= ImGui.Checkbox("Different voice per speaker", ref cfg.VaryVoices);
            changed |= ImGui.Checkbox("Stop when dialogue closes", ref cfg.StopOnClose);
            if (ImGui.BeginCombo("Default voice", cfg.Voice.Length > 0 ? cfg.Voice : "System default"))
            {
                foreach (var v in voices)
                    if (ImGui.Selectable(v, v == cfg.Voice)) { cfg.Voice = v; changed = true; }
                ImGui.EndCombo();
            }
            changed |= ImGui.SliderInt("Speed", ref cfg.Rate, -10, 10);
            changed |= ImGui.SliderInt("Volume", ref cfg.Volume, 0, 100);
            if (ImGui.Button("Test")) Speak("", "Well met, adventurer.");
            ImGui.SameLine();
            if (ImGui.Button("Stop")) StopAll();

            if (ImGui.CollapsingHeader("Chat channels"))
                foreach (var type in Choices)
                {
                    var on = cfg.Channels.Contains(type);
                    if (!ImGui.Checkbox(type.ToString(), ref on)) continue;
                    if (on) cfg.Channels.Add(type); else cfg.Channels.Remove(type);
                    changed = true;
                }
            if (changed) pi.SavePluginConfig(cfg);
        }
        ImGui.End();
    }
}
