using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Immutable;

namespace Ultfront.Simulation.Forces;

public enum FormationMode { Garrison, Deploying, Deployed, Packing, Marching, Episode }
public enum MaterialKind { Supply, Equipment, SpareParts }
public sealed record MaterialEvidence(string AllocationId, string FormationId, string Location, MaterialKind Kind, long Units);
public sealed record PersonnelSkill(string Skill, long Total, long Reserve, long Lost);
public sealed record PersonnelGroup(string Skill, long Count);
public sealed record EquipmentBuckets(long Total, long Serviceable, long Repair, long WrittenOff);
public sealed record CommandNode(string Id, string Location, bool Enabled);
public sealed record RouteLeg(string From, string To, long Duration);
public sealed record Attrition(string Cause, long EquipmentDamaged, long EquipmentWrittenOff, ImmutableArray<PersonnelGroup> PersonnelLost);
public sealed record PendingTransition(long StartedAt, long DueAt, string Destination, Attrition? Episode);
public sealed record RepairJob(long StartedAt, long DueAt, long Count, long Technicians);
public sealed record Formation(string Id, string Location, string CommandId, FormationMode Mode,
    ImmutableArray<PersonnelGroup> People, EquipmentBuckets Equipment, long SupplyThrough,
    PendingTransition? Pending = null, RepairJob? RepairJob = null);
public sealed record ForcesSnapshot(long Time, long IntentCounter, ImmutableArray<CommandNode> Commands,
    ImmutableArray<PersonnelSkill> Skills, ImmutableArray<Formation> Formations, ImmutableArray<string> UsedAllocationIds);
public sealed record EffectIntent(long Id, string FormationId, string Cause, string Kind, string Subject, long Count, long Time);
public sealed record AdvanceResult(ForcesState State, ImmutableArray<EffectIntent> Intents);
public sealed record Availability(bool Equipment, bool People, bool Supply, bool Command, bool Location,
    long ServiceableEquipment, long AssignedPeople, long BusyTechnicians);

/// <summary>Immutable, deterministic fictional aggregate consumer. All time values are caller-defined ticks.</summary>
public sealed class ForcesState
{
    private readonly ForcesSnapshot data;
    private ForcesState(ForcesSnapshot data) { Validate(data); this.data = data; }
    public static ForcesState Restore(ForcesSnapshot snapshot) => new(snapshot);
    public ForcesSnapshot Snapshot() => data;
    public long Time => data.Time;
    private static void Require(bool condition, string message) { if (!condition) throw new ArgumentException(message); }
    private static void Name(string value) => Require(!string.IsNullOrWhiteSpace(value), "A stable nonempty identifier is required.");
    private static long Sum(IEnumerable<long> values) { long n = 0; foreach (var v in values) n = checked(n + v); return n; }
    private Formation Find(string id) => data.Formations.Single(f => f.Id == id);
    private ForcesState Replace(Formation f, ForcesSnapshot? basis = null)
    {
        var s = basis ?? data;
        return new(s with { Formations = s.Formations.Select(x => x.Id == f.Id ? f : x).ToImmutableArray() });
    }
    private static long Due(long time, long duration) { Require(duration > 0, "Duration must be positive."); return checked(time + duration); }
    private ForcesSnapshot Spend(Formation f, MaterialEvidence evidence, MaterialKind kind, long units)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        Name(evidence.AllocationId);
        Require(units > 0 && evidence.Units == units && evidence.Kind == kind, "Exact positive external allocation required.");
        Require(evidence.FormationId == f.Id && evidence.Location == f.Location, "Allocation is not delivered to this formation's location.");
        Require(!data.UsedAllocationIds.Contains(evidence.AllocationId), "Allocation was already consumed.");
        return data with { UsedAllocationIds = data.UsedAllocationIds.Add(evidence.AllocationId) };
    }
    public Availability GetAvailability(string id)
    {
        var f = Find(id);
        return new(f.Equipment.Serviceable > 0, Sum(f.People.Select(p => p.Count)) > 0,
            f.SupplyThrough > Time, data.Commands.Any(c => c.Id == f.CommandId && c.Enabled && c.Location == f.Location),
            f.Mode == FormationMode.Deployed, f.Equipment.Serviceable, Sum(f.People.Select(p => p.Count)), f.RepairJob?.Technicians ?? 0);
    }
    public ForcesState SetCommandEnabled(string id, bool enabled)
    {
        Require(data.Commands.Any(c => c.Id == id), "Unknown command node.");
        Require(!data.Formations.Any(f => f.CommandId == id && f.Mode == FormationMode.Episode), "Cannot change command during a committed episode.");
        return new(data with { Commands = data.Commands.Select(c => c.Id == id ? c with { Enabled = enabled } : c).ToImmutableArray() });
    }
    public ForcesState AssignCommand(string id, string commandId)
    {
        var f = Find(id);
        Require(f.Mode == FormationMode.Garrison && f.RepairJob is null, "Command reassignment requires idle garrison.");
        Require(data.Commands.Any(c => c.Id == commandId && c.Location == f.Location), "Command must already be placed at this location.");
        return Replace(f with { CommandId = commandId });
    }
    public ForcesState AssignPersonnel(string id, string skill, long count)
    {
        var f = Find(id); Require(f.Mode == FormationMode.Garrison && f.RepairJob is null, "Assignment requires idle garrison.");
        var pool = data.Skills.Single(p => p.Skill == skill);
        Require(count > 0 && pool.Reserve >= count, "Insufficient finite personnel reserve.");
        var groups = f.People.Any(p => p.Skill == skill)
            ? f.People.Select(p => p.Skill == skill ? p with { Count = checked(p.Count + count) } : p).ToImmutableArray()
            : f.People.Add(new(skill, count));
        return Replace(f with { People = groups }, data with { Skills = data.Skills.Select(p => p.Skill == skill ? p with { Reserve = p.Reserve - count } : p).ToImmutableArray() });
    }
    public ForcesState Supply(string id, MaterialEvidence evidence, long duration)
    {
        var f = Find(id); Require(f.Mode is FormationMode.Garrison or FormationMode.Deployed, "Supply requires stationary formation.");
        var end = Due(Time, duration);
        // One externally consumed supply unit buys one formation-tick; no stored inventory is created.
        var s = Spend(f, evidence, MaterialKind.Supply, duration);
        Require(f.SupplyThrough <= Time, "Cannot overlap or double-credit a supply period.");
        return Replace(f with { SupplyThrough = end }, s);
    }
    public ForcesState ReplenishEquipment(string id, MaterialEvidence evidence)
    {
        var f = Find(id); Require(f.Mode == FormationMode.Garrison && f.RepairJob is null, "Replenishment requires idle garrison.");
        ArgumentNullException.ThrowIfNull(evidence);
        var s = Spend(f, evidence, MaterialKind.Equipment, evidence.Units);
        return Replace(f with { Equipment = f.Equipment with { Total = checked(f.Equipment.Total + evidence.Units), Serviceable = checked(f.Equipment.Serviceable + evidence.Units) } }, s);
    }
    public ForcesState Deploy(string id, long duration) => Transition(id, FormationMode.Garrison, FormationMode.Deploying, duration);
    public ForcesState Pack(string id, long duration) => Transition(id, FormationMode.Deployed, FormationMode.Packing, duration);
    private ForcesState Transition(string id, FormationMode from, FormationMode to, long duration)
    {
        var f = Find(id); Require(f.Mode == from && f.RepairJob is null, "Formation is not ready for transition.");
        var due = Due(Time, duration);
        Require(GetAvailability(id).Command && f.SupplyThrough >= due, "Command and supplies through completion required.");
        return Replace(f with { Mode = to, Pending = new(Time, due, f.Location, null) });
    }
    public ForcesState March(string id, ImmutableArray<RouteLeg> route)
    {
        var f = Find(id); Require(f.Mode == FormationMode.Garrison && f.RepairJob is null, "March requires idle garrison.");
        Require(!route.IsDefaultOrEmpty, "An explicit graph route is required.");
        Require(route.All(leg => leg is not null), "Route contains a null leg.");
        var at = f.Location; long duration = 0;
        foreach (var leg in route) { Name(leg.From); Name(leg.To); Require(leg.From == at && leg.From != leg.To && leg.Duration > 0, "Disconnected or zero-time route."); duration = checked(duration + leg.Duration); at = leg.To; }
        var due = Due(Time, duration);
        Require(GetAvailability(id).Command && f.SupplyThrough >= due, "March requires command and externally consumed supplies.");
        return Replace(f with { Mode = FormationMode.Marching, Pending = new(Time, due, at, null) });
    }
    public ForcesState StartRepair(string id, long count, long technicians, long duration, MaterialEvidence spareParts)
    {
        var f = Find(id); var due = Due(Time, duration);
        Require(f.Mode == FormationMode.Garrison && f.RepairJob is null, "Repair requires idle garrison.");
        Require(count > 0 && count <= f.Equipment.Repair && technicians > 0 && technicians <= f.People.Where(p => p.Skill == "technician").Select(p => p.Count).SingleOrDefault(), "Insufficient damaged equipment or finite technicians.");
        Require(checked(technicians * duration) >= count, "Insufficient labor time.");
        var s = Spend(f, spareParts, MaterialKind.SpareParts, count);
        return Replace(f with { RepairJob = new(Time, due, count, technicians) }, s);
    }
    public ForcesState WriteOff(string id, long count)
    {
        var f = Find(id); Require(f.Mode == FormationMode.Garrison && f.RepairJob is null && count > 0 && count <= f.Equipment.Repair, "Only unreserved damaged equipment may be written off in garrison.");
        return Replace(f with { Equipment = f.Equipment with { Repair = f.Equipment.Repair - count, WrittenOff = checked(f.Equipment.WrittenOff + count) } });
    }
    public ForcesState StartEpisode(string id, long duration, Attrition declared)
    {
        var f = Find(id); var due = Due(Time, duration); ValidateAttrition(declared, f);
        var a = GetAvailability(id);
        Require(f.Mode == FormationMode.Deployed && f.RepairJob is null && a.Command && a.People && a.Equipment && f.SupplyThrough >= due, "Episode requires deployed personnel, equipment, command and supplies through completion.");
        return Replace(f with { Mode = FormationMode.Episode, Pending = new(Time, due, f.Location, declared) });
    }
    public AdvanceResult AdvanceTo(long time)
    {
        Require(time >= Time, "Time cannot move backwards.");
        var skills = data.Skills; var counter = data.IntentCounter;
        var effects = ImmutableArray.CreateBuilder<EffectIntent>();
        // Process completions chronologically so tick-by-tick and leap advances allocate
        // identical intent IDs. Snapshot order remains the tie breaker and is preserved.
        var formations = data.Formations.ToBuilder();
        foreach (var index in Enumerable.Range(0, formations.Count)
            .OrderBy(i => data.Formations[i].Pending?.DueAt ?? long.MaxValue))
        {
            var f = formations[index];
            if (f.RepairJob is { } job && job.DueAt <= time)
                f = f with { RepairJob = null, Equipment = f.Equipment with { Repair = f.Equipment.Repair - job.Count, Serviceable = checked(f.Equipment.Serviceable + job.Count) } };
            if (f.Pending is not { } p || p.DueAt > time) { formations[index] = f; continue; }
            if (p.Episode is { } e)
            {
                void Emit(string kind, string subject, long count) { if (count > 0) effects.Add(new(checked(++counter), f.Id, e.Cause, kind, subject, count, p.DueAt)); }
                Emit("damage", "equipment", e.EquipmentDamaged); Emit("loss", "equipment", e.EquipmentWrittenOff);
                foreach (var loss in e.PersonnelLost)
                {
                    Emit("loss", loss.Skill, loss.Count);
                    skills = skills.Select(s => s.Skill == loss.Skill ? s with { Lost = checked(s.Lost + loss.Count) } : s).ToImmutableArray();
                }
                f = f with { People = f.People.Select(g => g with { Count = g.Count - e.PersonnelLost.Where(l => l.Skill == g.Skill).Select(l => l.Count).SingleOrDefault() }).ToImmutableArray(),
                    Equipment = f.Equipment with { Serviceable = f.Equipment.Serviceable - e.EquipmentDamaged - e.EquipmentWrittenOff, Repair = checked(f.Equipment.Repair + e.EquipmentDamaged), WrittenOff = checked(f.Equipment.WrittenOff + e.EquipmentWrittenOff) } };
            }
            formations[index] = f with { Pending = null, Location = p.Destination, Mode = f.Mode is FormationMode.Deploying or FormationMode.Episode ? FormationMode.Deployed : FormationMode.Garrison };
        }
        return new(new(data with { Time = time, Skills = skills, Formations = formations.ToImmutable(), IntentCounter = counter }), effects.ToImmutable());
    }
    private static void ValidateAttrition(Attrition e, Formation f)
    {
        ArgumentNullException.ThrowIfNull(e);
        Name(e.Cause); Require(e.EquipmentDamaged >= 0 && e.EquipmentWrittenOff >= 0 && checked(e.EquipmentDamaged + e.EquipmentWrittenOff) <= f.Equipment.Serviceable, "Attrition exceeds actual equipment.");
        Require(!e.PersonnelLost.IsDefault && e.PersonnelLost.All(p => p is not null) && e.PersonnelLost.Select(p => p.Skill).Distinct().Count() == e.PersonnelLost.Length, "Duplicate or missing loss groups.");
        foreach (var p in e.PersonnelLost) Require(p.Count > 0 && f.People.Any(g => g.Skill == p.Skill && g.Count >= p.Count), "Attrition exceeds actual personnel.");
    }
    private static void Validate(ForcesSnapshot s)
    {
        ArgumentNullException.ThrowIfNull(s);
        Require(s.Time >= 0 && s.IntentCounter >= 0 && !s.Commands.IsDefault && !s.Skills.IsDefault && !s.Formations.IsDefaultOrEmpty && !s.UsedAllocationIds.IsDefault, "Invalid snapshot header.");
        Require(s.Commands.All(c => c is not null) && s.Skills.All(p => p is not null) && s.Formations.All(f => f is not null && f.Equipment is not null), "Null snapshot record.");
        void Unique(IEnumerable<string> ids) { var a = ids.ToArray(); foreach (var id in a) Name(id); Require(a.Distinct(StringComparer.Ordinal).Count() == a.Length, "Duplicate identifier."); }
        Unique(s.Commands.Select(c => c.Id)); Unique(s.Skills.Select(p => p.Skill)); Unique(s.Formations.Select(f => f.Id)); Unique(s.UsedAllocationIds);
        foreach (var c in s.Commands) Name(c.Location);
        foreach (var f in s.Formations)
        {
            Name(f.Location); Require(s.Commands.Any(c => c.Id == f.CommandId), "Missing placed command.");
            Require(Enum.IsDefined(f.Mode) && !f.People.IsDefault && f.People.All(p => p is not null) && f.SupplyThrough >= 0, "Invalid formation."); Unique(f.People.Select(p => p.Skill));
            foreach (var p in f.People) Require(p.Count >= 0 && s.Skills.Any(g => g.Skill == p.Skill), "Invalid personnel.");
            var e = f.Equipment; Require(e.Total >= 0 && e.Serviceable >= 0 && e.Repair >= 0 && e.WrittenOff >= 0 && checked(e.Serviceable + e.Repair + e.WrittenOff) == e.Total, "Equipment conservation failed.");
            var pending = f.Mode is FormationMode.Deploying or FormationMode.Packing or FormationMode.Marching or FormationMode.Episode;
            Require(pending == (f.Pending is not null), "Transition state mismatch.");
            if (f.Pending is { } pnd)
            {
                Name(pnd.Destination); Require(pnd.StartedAt >= 0 && pnd.StartedAt <= s.Time && pnd.DueAt > s.Time && pnd.DueAt > pnd.StartedAt && f.SupplyThrough >= pnd.DueAt, "Invalid transition time or supply.");
                Require((f.Mode == FormationMode.Episode) == (pnd.Episode is not null), "Episode mismatch.");
                Require(f.Mode == FormationMode.Marching || pnd.Destination == f.Location, "Stationary transition cannot teleport.");
                if (pnd.Episode is { } attrition) { ValidateAttrition(attrition, f); Require(s.Commands.Any(c => c.Id == f.CommandId && c.Enabled && c.Location == f.Location) && e.Serviceable > 0 && Sum(f.People.Select(g => g.Count)) > 0, "Invalid pending episode prerequisites."); }
            }
            if (f.RepairJob is { } job)
                Require(f.Mode == FormationMode.Garrison && job.StartedAt >= 0 && job.StartedAt <= s.Time && job.DueAt > s.Time && job.Count > 0 && job.Count <= e.Repair && job.Technicians > 0 && job.Technicians <= f.People.Where(p => p.Skill == "technician").Select(p => p.Count).SingleOrDefault() && checked(job.Technicians * (job.DueAt - job.StartedAt)) >= job.Count, "Invalid repair reservation.");
        }
        foreach (var skill in s.Skills)
            Require(skill.Total >= 0 && skill.Reserve >= 0 && skill.Lost >= 0 && checked(skill.Reserve + skill.Lost + Sum(s.Formations.SelectMany(f => f.People).Where(p => p.Skill == skill.Skill).Select(p => p.Count))) == skill.Total, "Personnel conservation failed.");
    }
}
