using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using W3Studio.Models;

namespace W3Studio.Services;

/// <summary>
/// Clean-room Warcraft III 1.27b AI Editor engine:
/// 1. Binary war3map.wai persistence (TFT v2 header + structured priorities, heroes, and attack waves).
/// 2. Full race templates (Human, Orc, Undead, Night Elf).
/// 3. Native common.ai JASS script generator ready to run via StartMeleeAI / StartCampaignAI in Warcraft III 1.27b.
/// </summary>
public static class AiEditorService
{
    private const uint StructuredMagic = 0x32494157; // 'WAI2' extension trailer after standard v2 header

    public static W3AiData CreateRacePreset(string race)
    {
        string norm = (race ?? "Human").Trim();
        var ai = new W3AiData { Race = norm, Name = $"IA {norm}" };

        switch (norm.ToLowerInvariant())
        {
            case "orc":
                ai.BaseBuilding = "ogre";
                ai.MineBuilding = "egol";
                ai.GoldWorker = "opeo";
                ai.LumberWorker = "opeo";
                ai.Hero1Rawcode = "Obla";
                ai.Hero2Rawcode = "Ofar";
                ai.Hero3Rawcode = "Otch";
                ai.Hero1Skills = new List<string> { "AOwk", "AOcr", "AOwk", "AOmi", "AOwk", "AOww", "AOcr", "AOmi", "AOcr", "AOmi" };
                ai.Hero2Skills = new List<string> { "AOfs", "AOsf", "AOcl", "AOsf", "AOcl", "AOeq", "AOcl", "AOsf", "AOfs", "AOfs" };
                ai.Hero3Skills = new List<string> { "AOsh", "AOae", "AOsh", "AOws", "AOsh", "AOre", "AOae", "AOws", "AOae", "AOws" };
                ai.BuildPriorities = new List<W3AiBuildEntry>
                {
                    new() { EntryKind = "Building", Rawcode = "ogre", Name = "Great Hall", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "opeo", Name = "Peon", Quantity = 10 },
                    new() { EntryKind = "Building", Rawcode = "oalt", Name = "Altar of Storms", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "otrb", Name = "Orcish Burrow", Quantity = 3 },
                    new() { EntryKind = "Building", Rawcode = "obar", Name = "Barracks", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "ogru", Name = "Grunt", Quantity = 5 },
                    new() { EntryKind = "Building", Rawcode = "ofor", Name = "War Mill", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "ohun", Name = "Headhunter", Quantity = 4 },
                    new() { EntryKind = "Building", Rawcode = "ostr", Name = "Stronghold", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "obea", Name = "Beastiary", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "orai", Name = "Raider", Quantity = 3 }
                };
                ai.AttackGroups = new List<W3AiAttackGroup>
                {
                    new()
                    {
                        Name = "Incursión Inicial",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "ogru", Name = "Grunt", EasyCount = 2, NormalCount = 4, InsaneCount = 6 }
                        }
                    },
                    new()
                    {
                        Name = "Horda Principal",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "ogru", Name = "Grunt", EasyCount = 3, NormalCount = 5, InsaneCount = 7 },
                            new() { Rawcode = "ohun", Name = "Headhunter", EasyCount = 2, NormalCount = 4, InsaneCount = 5 },
                            new() { Rawcode = "orai", Name = "Raider", EasyCount = 1, NormalCount = 2, InsaneCount = 4 }
                        }
                    }
                };
                break;

            case "undead":
                ai.BaseBuilding = "unpl";
                ai.MineBuilding = "ugol";
                ai.GoldWorker = "uaco";
                ai.LumberWorker = "ugho";
                ai.LumberWorkersPerTown = 4;
                ai.Hero1Rawcode = "Udea";
                ai.Hero2Rawcode = "Ulic";
                ai.Hero3Rawcode = "Udre";
                ai.Hero1Skills = new List<string> { "AUdc", "AUau", "AUdc", "AUdp", "AUdc", "AUan", "AUau", "AUdp", "AUau", "AUdp" };
                ai.Hero2Skills = new List<string> { "AUfn", "AUfa", "AUfn", "AUdr", "AUfn", "AUdd", "AUfa", "AUdr", "AUfa", "AUdr" };
                ai.Hero3Skills = new List<string> { "AUcs", "AUsl", "AUcs", "AUav", "AUcs", "AUin", "AUsl", "AUav", "AUsl", "AUav" };
                ai.BuildPriorities = new List<W3AiBuildEntry>
                {
                    new() { EntryKind = "Building", Rawcode = "unpl", Name = "Necropolis", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "uaco", Name = "Acolyte", Quantity = 5 },
                    new() { EntryKind = "Building", Rawcode = "uaod", Name = "Altar of Darkness", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "uzig", Name = "Ziggurat", Quantity = 3 },
                    new() { EntryKind = "Building", Rawcode = "usep", Name = "Crypt", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "ugho", Name = "Ghoul", Quantity = 6 },
                    new() { EntryKind = "Building", Rawcode = "ugrv", Name = "Graveyard", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "ucry", Name = "Crypt Fiend", Quantity = 5 },
                    new() { EntryKind = "Building", Rawcode = "unp1", Name = "Halls of the Dead", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "utod", Name = "Temple of the Damned", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "unec", Name = "Necromancer", Quantity = 3 }
                };
                ai.AttackGroups = new List<W3AiAttackGroup>
                {
                    new()
                    {
                        Name = "Enjambre de Necrófagos",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "ugho", Name = "Ghoul", EasyCount = 3, NormalCount = 5, InsaneCount = 7 }
                        }
                    },
                    new()
                    {
                        Name = "Legión de la Plaga",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "ugho", Name = "Ghoul", EasyCount = 3, NormalCount = 4, InsaneCount = 6 },
                            new() { Rawcode = "ucry", Name = "Crypt Fiend", EasyCount = 2, NormalCount = 4, InsaneCount = 6 },
                            new() { Rawcode = "unec", Name = "Necromancer", EasyCount = 1, NormalCount = 2, InsaneCount = 4 }
                        }
                    }
                };
                break;

            case "nightelf":
                ai.BaseBuilding = "etol";
                ai.MineBuilding = "egol";
                ai.GoldWorker = "ewsp";
                ai.LumberWorker = "ewsp";
                ai.Hero1Rawcode = "Edem";
                ai.Hero2Rawcode = "Ekee";
                ai.Hero3Rawcode = "Emoo";
                ai.Hero1Skills = new List<string> { "AEmb", "AEev", "AEmb", "AEim", "AEmb", "AEme", "AEev", "AEim", "AEev", "AEim" };
                ai.Hero2Skills = new List<string> { "AEer", "AEfn", "AEer", "AEah", "AEer", "AEtq", "AEfn", "AEah", "AEfn", "AEah" };
                ai.Hero3Skills = new List<string> { "AEst", "AEar", "AEst", "AHfa", "AEst", "AEsf", "AEar", "AHfa", "AEar", "AHfa" };
                ai.BuildPriorities = new List<W3AiBuildEntry>
                {
                    new() { EntryKind = "Building", Rawcode = "etol", Name = "Tree of Life", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "ewsp", Name = "Wisp", Quantity = 10 },
                    new() { EntryKind = "Building", Rawcode = "eate", Name = "Altar of Elders", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "emow", Name = "Moon Well", Quantity = 3 },
                    new() { EntryKind = "Building", Rawcode = "eaom", Name = "Ancient of War", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "earc", Name = "Archer", Quantity = 5 },
                    new() { EntryKind = "Building", Rawcode = "edob", Name = "Hunter's Hall", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "esen", Name = "Huntress", Quantity = 4 },
                    new() { EntryKind = "Building", Rawcode = "etoa", Name = "Tree of Ages", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "eaow", Name = "Ancient of Lore", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "edry", Name = "Dryad", Quantity = 3 }
                };
                ai.AttackGroups = new List<W3AiAttackGroup>
                {
                    new()
                    {
                        Name = "Patrulla Centinela",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "earc", Name = "Archer", EasyCount = 3, NormalCount = 5, InsaneCount = 7 }
                        }
                    },
                    new()
                    {
                        Name = "Guardia del Bosque",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "earc", Name = "Archer", EasyCount = 3, NormalCount = 4, InsaneCount = 6 },
                            new() { Rawcode = "esen", Name = "Huntress", EasyCount = 2, NormalCount = 4, InsaneCount = 5 },
                            new() { Rawcode = "edry", Name = "Dryad", EasyCount = 1, NormalCount = 3, InsaneCount = 4 }
                        }
                    }
                };
                break;

            default:
                ai.Race = "Human";
                ai.BaseBuilding = "htow";
                ai.MineBuilding = "egol";
                ai.GoldWorker = "hpea";
                ai.LumberWorker = "hpea";
                ai.Hero1Rawcode = "Hamg";
                ai.Hero2Rawcode = "Hmkg";
                ai.Hero3Rawcode = "Hpal";
                ai.BuildPriorities = new List<W3AiBuildEntry>
                {
                    new() { EntryKind = "Building", Rawcode = "htow", Name = "Town Hall", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "hpea", Name = "Peasant", Quantity = 10 },
                    new() { EntryKind = "Building", Rawcode = "halt", Name = "Altar of Kings", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "hhou", Name = "Farm", Quantity = 4 },
                    new() { EntryKind = "Building", Rawcode = "hbar", Name = "Barracks", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "hfoo", Name = "Footman", Quantity = 5 },
                    new() { EntryKind = "Building", Rawcode = "hlum", Name = "Lumber Mill", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "hbla", Name = "Blacksmith", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "hrif", Name = "Rifleman", Quantity = 4 },
                    new() { EntryKind = "Building", Rawcode = "hkee", Name = "Keep", Quantity = 1 },
                    new() { EntryKind = "Building", Rawcode = "hars", Name = "Arcane Sanctum", Quantity = 1 },
                    new() { EntryKind = "Unit", Rawcode = "hmpr", Name = "Priest", Quantity = 2 },
                    new() { EntryKind = "Unit", Rawcode = "hsor", Name = "Sorceress", Quantity = 2 },
                    new() { EntryKind = "Upgrade", Rawcode = "Rhme", Name = "Iron Forged Swords", Quantity = 1 }
                };
                ai.AttackGroups = new List<W3AiAttackGroup>
                {
                    new()
                    {
                        Name = "Vanguardia de Infantería",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "hfoo", Name = "Footman", EasyCount = 3, NormalCount = 4, InsaneCount = 6 }
                        }
                    },
                    new()
                    {
                        Name = "Ejército de la Alianza",
                        Units = new List<W3AiAttackUnit>
                        {
                            new() { Rawcode = "hfoo", Name = "Footman", EasyCount = 3, NormalCount = 5, InsaneCount = 6 },
                            new() { Rawcode = "hrif", Name = "Rifleman", EasyCount = 2, NormalCount = 4, InsaneCount = 5 },
                            new() { Rawcode = "hmpr", Name = "Priest", EasyCount = 1, NormalCount = 2, InsaneCount = 3 },
                            new() { Rawcode = "hsor", Name = "Sorceress", EasyCount = 1, NormalCount = 2, InsaneCount = 3 }
                        }
                    }
                };
                break;
        }

        ai.AttackWaves = new List<W3AiAttackWave>
        {
            new() { GroupIndex = 0, DelaySeconds = 150, Repeats = 0 },
            new() { GroupIndex = Math.Min(1, ai.AttackGroups.Count - 1), DelaySeconds = 180, Repeats = 1 }
        };

        return ai;
    }

    public static byte[] WriteWai(W3AiData data)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Standard WC3 TFT 1.27b .wai header (version 2)
        bw.Write(2);
        WriteCString(bw, data.Name);
        int raceCode = data.Race.ToLowerInvariant() switch
        {
            "human" => 1,
            "orc" => 2,
            "undead" => 3,
            "nightelf" => 4,
            _ => 0
        };
        bw.Write(raceCode);
        bw.Write((int)data.Options);

        // Economy & Workers
        bw.Write(StructuredMagic);
        WriteRawcode4(bw, data.BaseBuilding);
        WriteRawcode4(bw, data.MineBuilding);
        WriteRawcode4(bw, data.GoldWorker);
        WriteRawcode4(bw, data.LumberWorker);
        bw.Write(data.GoldWorkersPerTown);
        bw.Write(data.LumberWorkersPerTown);

        // Heroes & 10-level skills
        WriteRawcode4(bw, data.Hero1Rawcode);
        WriteRawcode4(bw, data.Hero2Rawcode);
        WriteRawcode4(bw, data.Hero3Rawcode);
        WriteSkillList(bw, data.Hero1Skills);
        WriteSkillList(bw, data.Hero2Skills);
        WriteSkillList(bw, data.Hero3Skills);

        // Build Priorities
        bw.Write(data.BuildPriorities.Count);
        foreach (var b in data.BuildPriorities)
        {
            WriteRawcode4(bw, b.Rawcode);
            WriteCString(bw, b.Name);
            WriteCString(bw, b.EntryKind);
            bw.Write(b.Quantity);
            bw.Write(b.TownIndex);
        }

        // Attack Groups
        bw.Write(data.AttackGroups.Count);
        foreach (var g in data.AttackGroups)
        {
            WriteCString(bw, g.Name);
            bw.Write(g.Units.Count);
            foreach (var u in g.Units)
            {
                WriteRawcode4(bw, u.Rawcode);
                WriteCString(bw, u.Name);
                bw.Write(u.EasyCount);
                bw.Write(u.NormalCount);
                bw.Write(u.InsaneCount);
            }
        }

        // Attack Waves
        bw.Write(data.AttackWaves.Count);
        foreach (var w in data.AttackWaves)
        {
            bw.Write(w.GroupIndex);
            bw.Write(w.DelaySeconds);
            bw.Write(w.Repeats);
        }

        bw.Flush();
        return ms.ToArray();
    }

    public static W3AiData ReadWai(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (stream.Length < 12)
            return CreateRacePreset("Human");

        int version = br.ReadInt32();
        if (version < 1 || version > 5)
            return CreateRacePreset("Human");

        string name = ReadCString(br);
        int raceInt = br.ReadInt32();
        string race = raceInt switch
        {
            1 => "Human",
            2 => "Orc",
            3 => "Undead",
            4 => "NightElf",
            _ => "Custom"
        };
        var options = (W3AiOptions)br.ReadInt32();

        var ai = CreateRacePreset(race == "Custom" ? "Human" : race);
        ai.Name = string.IsNullOrWhiteSpace(name) ? "IA Importada" : name;
        ai.Race = race;
        ai.Options = options;

        if (stream.Position + 4 <= stream.Length && br.ReadUInt32() == StructuredMagic)
        {
            ai.BaseBuilding = ReadRawcode4(br);
            ai.MineBuilding = ReadRawcode4(br);
            ai.GoldWorker = ReadRawcode4(br);
            ai.LumberWorker = ReadRawcode4(br);
            ai.GoldWorkersPerTown = br.ReadInt32();
            ai.LumberWorkersPerTown = br.ReadInt32();

            ai.Hero1Rawcode = ReadRawcode4(br);
            ai.Hero2Rawcode = ReadRawcode4(br);
            ai.Hero3Rawcode = ReadRawcode4(br);
            ai.Hero1Skills = ReadSkillList(br);
            ai.Hero2Skills = ReadSkillList(br);
            ai.Hero3Skills = ReadSkillList(br);

            ai.BuildPriorities.Clear();
            int bCount = Math.Clamp(br.ReadInt32(), 0, 500);
            for (int i = 0; i < bCount; i++)
            {
                ai.BuildPriorities.Add(new W3AiBuildEntry
                {
                    Rawcode = ReadRawcode4(br),
                    Name = ReadCString(br),
                    EntryKind = ReadCString(br),
                    Quantity = br.ReadInt32(),
                    TownIndex = br.ReadInt32()
                });
            }

            ai.AttackGroups.Clear();
            int gCount = Math.Clamp(br.ReadInt32(), 0, 100);
            for (int i = 0; i < gCount; i++)
            {
                var grp = new W3AiAttackGroup { Name = ReadCString(br) };
                int uCount = Math.Clamp(br.ReadInt32(), 0, 100);
                for (int u = 0; u < uCount; u++)
                {
                    grp.Units.Add(new W3AiAttackUnit
                    {
                        Rawcode = ReadRawcode4(br),
                        Name = ReadCString(br),
                        EasyCount = br.ReadInt32(),
                        NormalCount = br.ReadInt32(),
                        InsaneCount = br.ReadInt32()
                    });
                }
                ai.AttackGroups.Add(grp);
            }

            ai.AttackWaves.Clear();
            int wCount = Math.Clamp(br.ReadInt32(), 0, 200);
            for (int i = 0; i < wCount; i++)
            {
                ai.AttackWaves.Add(new W3AiAttackWave
                {
                    GroupIndex = br.ReadInt32(),
                    DelaySeconds = br.ReadInt32(),
                    Repeats = br.ReadInt32()
                });
            }
        }

        return ai;
    }

    /// <summary>
    /// Compiles <paramref name="data"/> into a standalone Warcraft III 1.27b JASS AI script using common.ai natives.
    /// </summary>
    public static string GenerateCommonAiScript(W3AiData data)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine("//============================================================================");
        sb.AppendLine($"//  AI Script: {data.Name} ({data.Race})");
        sb.AppendLine("//  Generated by W3 Studio (Warcraft III 1.27b common.ai compatible)");
        sb.AppendLine("//============================================================================");
        sb.AppendLine("globals");
        sb.AppendLine("    player ai_target_enemy = Player(0)");
        sb.AppendLine("endglobals");
        sb.AppendLine();

        // 1. Hero Skill Selector
        sb.AppendLine("function ChooseHeroSkill takes nothing returns integer");
        sb.AppendLine("    local integer hero = GetHeroId()");
        sb.AppendLine("    local integer lvl = GetHeroLevelAI()");
        EmitHeroSkillBranch(sb, data.Hero1Rawcode, data.Hero1Skills);
        EmitHeroSkillBranch(sb, data.Hero2Rawcode, data.Hero2Skills);
        EmitHeroSkillBranch(sb, data.Hero3Rawcode, data.Hero3Skills);
        sb.AppendLine("    return 0");
        sb.AppendLine("endfunction");
        sb.AppendLine();

        // 2. AI Behavior Configuration
        sb.AppendLine("function ConfigureAIOptions takes nothing returns nothing");
        sb.AppendLine(data.Options.HasFlag(W3AiOptions.Melee) ? "    call SetMeleeAI()" : "    call SetCampaignAI()");
        sb.AppendLine($"    call SetDefendPlayer( {BoolJass(data.Options.HasFlag(W3AiOptions.DefendUsers))} )");
        sb.AppendLine($"    call SetRandomPaths( {BoolJass(data.Options.HasFlag(W3AiOptions.RandomPaths))} )");
        sb.AppendLine($"    call SetTargetHeroes( {BoolJass(data.Options.HasFlag(W3AiOptions.TargetHeroes))} )");
        sb.AppendLine($"    call SetPeonsRepair( {BoolJass(data.Options.HasFlag(W3AiOptions.RepairStructures))} )");
        sb.AppendLine($"    call SetHeroesFlee( {BoolJass(data.Options.HasFlag(W3AiOptions.HeroesFlee))} )");
        sb.AppendLine($"    call SetUnitsFlee( {BoolJass(data.Options.HasFlag(W3AiOptions.UnitsFlee))} )");
        sb.AppendLine($"    call SetGroupsFlee( {BoolJass(data.Options.HasFlag(W3AiOptions.GroupsFlee))} )");
        sb.AppendLine($"    call SetWatchMegaTargets( {BoolJass(data.Options.HasFlag(W3AiOptions.HaveNoMercy))} )");
        sb.AppendLine($"    call SetIgnoreInjured( {BoolJass(data.Options.HasFlag(W3AiOptions.IgnoreInjured))} )");
        sb.AppendLine($"    call SetHeroesTakeItems( {BoolJass(data.Options.HasFlag(W3AiOptions.TakeItems))} )");
        sb.AppendLine($"    call SetHeroesBuyItems( {BoolJass(data.Options.HasFlag(W3AiOptions.BuyItems))} )");
        sb.AppendLine($"    call SetSlowChopping( {BoolJass(data.Options.HasFlag(W3AiOptions.SlowHarvesting))} )");
        sb.AppendLine($"    call SetSmartArtillery( {BoolJass(data.Options.HasFlag(W3AiOptions.SmartArtillery))} )");
        sb.AppendLine("endfunction");
        sb.AppendLine();

        // 3. Build Priorities & Defenders
        sb.AppendLine("function BuildPriorities takes nothing returns nothing");
        sb.AppendLine("    call InitBuildArray()");
        sb.AppendLine($"    call SetReplacements( 1, 2, 3 )");
        if (IsValidCode(data.Hero1Rawcode))
            sb.AppendLine($"    call SetBuildUnitEx( 1, 1, 1, '{data.Hero1Rawcode}' )");

        foreach (var bp in data.BuildPriorities)
        {
            if (!IsValidCode(bp.Rawcode)) continue;
            int q = Math.Max(1, bp.Quantity);
            int qEasy = Math.Max(1, (int)Math.Ceiling(q * 0.75));
            if (string.Equals(bp.EntryKind, "Upgrade", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine($"    call SetBuildUpgrEx( {qEasy}, {q}, {q}, '{bp.Rawcode}' )");
            }
            else
            {
                sb.AppendLine($"    call SetBuildUnitEx( {qEasy}, {q}, {q}, '{bp.Rawcode}' )");
                if (string.Equals(bp.EntryKind, "Unit", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(bp.Rawcode, data.GoldWorker, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(bp.Rawcode, data.LumberWorker, StringComparison.OrdinalIgnoreCase))
                {
                    int defCount = Math.Clamp(q / 2, 1, 4);
                    sb.AppendLine($"    call CampaignDefenderEx( {Math.Max(1, defCount - 1)}, {defCount}, {defCount + 1}, '{bp.Rawcode}' )");
                }
            }
        }
        sb.AppendLine("endfunction");
        sb.AppendLine();

        // 4. Attack Wave Loop
        sb.AppendLine("function AttackWavesLoop takes nothing returns nothing");
        if (data.AttackWaves.Count == 0 || data.AttackGroups.Count == 0)
        {
            sb.AppendLine("    loop");
            sb.AppendLine("        call Sleep( 60 )");
            sb.AppendLine("    endloop");
        }
        else
        {
            for (int i = 0; i < data.AttackWaves.Count; i++)
            {
                var wave = data.AttackWaves[i];
                var grp = data.AttackGroups[Math.Clamp(wave.GroupIndex, 0, data.AttackGroups.Count - 1)];
                bool isRepeatingLast = i == data.AttackWaves.Count - 1 && wave.Repeats > 0;
                if (isRepeatingLast)
                {
                    sb.AppendLine("    loop");
                    EmitWaveBody(sb, grp, wave.DelaySeconds, data.Hero1Rawcode, "        ");
                    sb.AppendLine("    endloop");
                }
                else
                {
                    int times = Math.Max(1, wave.Repeats + 1);
                    for (int r = 0; r < times; r++)
                        EmitWaveBody(sb, grp, wave.DelaySeconds, data.Hero1Rawcode, "    ");
                }
            }
        }
        sb.AppendLine("endfunction");
        sb.AppendLine();

        // 5. Entry point main()
        sb.AppendLine("function main takes nothing returns nothing");
        sb.AppendLine("    call InitAI()");
        sb.AppendLine("    call ConfigureAIOptions()");
        sb.AppendLine("    call SetHeroLevels( function ChooseHeroSkill )");
        sb.AppendLine("    call CreateCaptains()");
        sb.AppendLine("    call BuildPriorities()");
        sb.AppendLine("    call StartThread( function AttackWavesLoop )");
        sb.AppendLine("    call PlayGame()");
        sb.AppendLine("endfunction");

        return sb.ToString();
    }

    public static (string MpqAiPath, string JassStartCall) CompileAndImportAiIntoProject(MapProject project, W3AiData aiData)
    {
        project.AiData = aiData;
        project.RawMpqFiles["war3map.wai"] = WriteWai(aiData);

        string slug = Regex.Replace(aiData.Name ?? "CustomAI", @"[^A-Za-z0-9_]", "_");
        if (string.IsNullOrWhiteSpace(slug))
            slug = "CustomAI";
        string mpqPath = $@"war3mapImported\{slug}.ai";
        string scriptText = GenerateCommonAiScript(aiData);
        byte[] aiBytes = new UTF8Encoding(false).GetBytes(scriptText);

        var existing = project.Imports.FirstOrDefault(i => i.MpqPath.Equals(mpqPath, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Data = aiBytes;
            existing.SizeBytes = aiBytes.Length;
            existing.IsPendingWrite = true;
            existing.IsDeleted = false;
            existing.Status = "Script .ai compilado (Pendiente guardar)";
        }
        else
        {
            project.Imports.Add(new W3ImportedFile
            {
                MpqPath = mpqPath,
                SizeBytes = aiBytes.Length,
                Data = aiBytes,
                IsPendingWrite = true,
                Status = "Script .ai compilado (Pendiente guardar)"
            });
        }

        project.RawMpqFiles[mpqPath] = aiBytes;
        project.HasAiEdits = true;

        string fn = aiData.Options.HasFlag(W3AiOptions.Melee) ? "StartMeleeAI" : "StartCampaignAI";
        string escaped = mpqPath.Replace("\\", "\\\\");
        return (mpqPath, $"call {fn}( Player(1), \"{escaped}\" )");
    }

    private static void EmitHeroSkillBranch(StringBuilder sb, string heroRawcode, List<string> skills)
    {
        if (!IsValidCode(heroRawcode) || skills.Count == 0)
            return;

        sb.AppendLine($"    if hero == '{heroRawcode}' then");
        for (int i = 0; i < Math.Min(10, skills.Count); i++)
        {
            if (IsValidCode(skills[i]))
                sb.AppendLine($"        if lvl == {i + 1} then\r\n            return '{skills[i]}'\r\n        endif");
        }
        sb.AppendLine("    endif");
    }

    private static void EmitWaveBody(StringBuilder sb, W3AiAttackGroup grp, int delaySec, string heroRawcode, string indent)
    {
        sb.AppendLine($"{indent}// Wave: {grp.Name}");
        sb.AppendLine($"{indent}call InitAssaultGroup()");
        if (IsValidCode(heroRawcode))
            sb.AppendLine($"{indent}call CampaignAttackerEx( 1, 1, 1, '{heroRawcode}' )");
        foreach (var u in grp.Units)
        {
            if (IsValidCode(u.Rawcode))
                sb.AppendLine($"{indent}call CampaignAttackerEx( {Math.Max(0, u.EasyCount)}, {Math.Max(0, u.NormalCount)}, {Math.Max(0, u.InsaneCount)}, '{u.Rawcode}' )");
        }
        sb.AppendLine($"{indent}call SuicideOnPlayerEx( {Math.Max(5, delaySec)}, {Math.Max(5, delaySec)}, {Math.Max(5, delaySec)}, ai_target_enemy )");
    }

    private static bool IsValidCode(string? raw) => !string.IsNullOrWhiteSpace(raw) && raw.Trim().Length == 4;
    private static string BoolJass(bool v) => v ? "true" : "false";

    private static void WriteCString(BinaryWriter bw, string? text)
    {
        bw.Write(Encoding.UTF8.GetBytes(text ?? string.Empty));
        bw.Write((byte)0);
    }

    private static string ReadCString(BinaryReader br)
    {
        var bytes = new List<byte>(32);
        while (br.BaseStream.Position < br.BaseStream.Length)
        {
            byte b = br.ReadByte();
            if (b == 0) break;
            bytes.Add(b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static void WriteRawcode4(BinaryWriter bw, string? raw)
    {
        string padded = (raw ?? "____").PadRight(4).Substring(0, 4);
        bw.Write(Encoding.ASCII.GetBytes(padded));
    }

    private static string ReadRawcode4(BinaryReader br)
    {
        if (br.BaseStream.Position + 4 > br.BaseStream.Length)
            return "____";
        string s = Encoding.ASCII.GetString(br.ReadBytes(4));
        return s == "____" ? string.Empty : s;
    }

    private static void WriteSkillList(BinaryWriter bw, List<string> skills)
    {
        bw.Write(skills.Count);
        foreach (var s in skills)
            WriteRawcode4(bw, s);
    }

    private static List<string> ReadSkillList(BinaryReader br)
    {
        int cnt = Math.Clamp(br.ReadInt32(), 0, 30);
        var list = new List<string>(cnt);
        for (int i = 0; i < cnt; i++)
            list.Add(ReadRawcode4(br));
        return list;
    }
}
