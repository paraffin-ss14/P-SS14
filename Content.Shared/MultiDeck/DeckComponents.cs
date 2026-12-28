using Content.Shared.ActionBlocker;
using Content.Shared.Movement.Events;
using Robust.Shared.GameStates;
using Robust.Shared.Configuration;

namespace Content.Shared.MultiDeck;

[CVarDefs]
public sealed class DeckCVars
{
    // Full blueprints can reveal sealed rooms. Only opt in on trusted servers.
    public static readonly CVarDef<bool> FullPlans =
        CVarDef.Create("multideck.full_plans", false, CVar.SERVERONLY);
}

/// <summary>Replicated on the actual grid. The player's parent grid determines the displayed level.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class DeckLevelComponent : Component
{
    [DataField, AutoNetworkedField] public int Index;
    [DataField, AutoNetworkedField] public int Count;
    [AutoNetworkedField] public bool FullPlans;
    [AutoNetworkedField] public uint Generation;
}

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class DeckAccessComponent : Component
{
    [DataField, AutoNetworkedField] public bool Lift;
    [DataField, AutoNetworkedField] public bool Down;
}

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(raiseAfterAutoHandleState: true)]
public sealed partial class DeckHatchComponent : Component
{
    [DataField, AutoNetworkedField] public bool Open;
}

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class DeckFallingComponent : Component
{
    // One unit is 1/16 of a deck. The server samples the actual BEPU pose.
    [AutoNetworkedField] public byte Descent;
}

/// <summary>Use the game's movement gate so a fall cannot be predicted as ordinary walking.</summary>
public sealed partial class DeckMovementSystem : EntitySystem
{
    [Dependency] private ActionBlockerSystem _blocker = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<DeckFallingComponent, ComponentStartup>(Start);
        SubscribeLocalEvent<DeckFallingComponent, ComponentShutdown>(Stop);
        SubscribeLocalEvent<DeckFallingComponent, UpdateCanMoveEvent>(Block);
    }

    private void Start(Entity<DeckFallingComponent> ent, ref ComponentStartup ev)
        => _blocker.UpdateCanMove(ent.Owner);

    private void Stop(Entity<DeckFallingComponent> ent, ref ComponentShutdown ev)
    {
        if (!TerminatingOrDeleted(ent.Owner))
            _blocker.UpdateCanMove(ent.Owner);
    }

    private void Block(Entity<DeckFallingComponent> ent, ref UpdateCanMoveEvent ev)
    {
        if (ent.Comp.LifeStage <= ComponentLifeStage.Running)
            ev.Cancel();
    }
}
