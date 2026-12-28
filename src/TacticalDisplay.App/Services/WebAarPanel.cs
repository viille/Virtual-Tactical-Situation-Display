using System.Globalization;
using TacticalDisplay.App.Commands;
using TacticalDisplay.App.ViewModels;

namespace TacticalDisplay.App.Services;

/// <summary>The refueling panel of the tablet: the same texts and actions as the desktop panel.</summary>
public sealed record WebAarPanel
{
    public const string CommandPrefix = "aar:";

    public bool IsTanker { get; init; }
    public bool IsReceiver { get; init; }
    public bool HasOperation { get; init; }
    /// <summary>What the buttons are for: the page sends it back with the command.</summary>
    public string OperationId { get; init; } = "";
    public string NextOperationId { get; init; } = "";
    public string StepId { get; init; } = "";
    public string PartnerTitle { get; init; } = "";
    public string PartnerDetail { get; init; } = "";
    public string GiveLeft { get; init; } = "";
    public string Light { get; init; } = "";
    public bool IsFlashing { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public bool IsDry { get; init; }
    public string Call { get; init; } = "";
    public bool ShowStep { get; init; }
    public string StepText { get; init; } = "";
    public bool CanStep { get; init; }
    public bool ShowFuel { get; init; }
    public bool ShowPlan { get; init; }
    public string MovedLabel { get; init; } = "";
    public string Moved { get; init; } = "";
    public string Rate { get; init; } = "";
    public string ThirdLabel { get; init; } = "";
    public string Third { get; init; } = "";
    public double Progress { get; init; }
    public string Unit { get; init; } = "KG";
    public bool CanHold { get; init; }
    public bool CanDisconnect { get; init; }
    public bool CanBreakaway { get; init; }
    public bool CanReconcile { get; init; }
    public bool CanChangeMode { get; init; }
    public string ModeText { get; init; } = "";
    public string BackToQueueText { get; init; } = "";
    public string StationText { get; init; } = "";
    public string QueueTitle { get; init; } = "";
    public string AcceptText { get; init; } = "";
    public string BreakawayText { get; init; } = "";
    public string HoldText { get; init; } = "";
    public string DisconnectText { get; init; } = "";
    public string BreakawayOneText { get; init; } = "";
    public bool ShowBreakawayOne { get; init; }
    public string MoveStationText { get; init; } = "";
    public Item[] Stations { get; init; } = [];
    public bool HasNext { get; init; }
    public bool ShowRequestForm { get; init; }
    public bool ShowJoin { get; init; }
    public string JoinText { get; init; } = "";
    public string AvailabilityText { get; init; } = "";
    public bool UseDry { get; init; }
    public string RequestText { get; init; } = "";
    public string RequestedAmount { get; init; } = "";
    public string PlannedAmount { get; init; } = "";
    public string Reserve { get; init; } = "";
    public string Status { get; init; } = "";
    public bool ShowTacan { get; init; }
    public string TacanChannel { get; init; } = "";
    public string TacanMiles { get; init; } = "";
    public double TacanCard { get; init; }
    public double? TacanNeedle { get; init; }
    public string TacanCourse { get; init; } = "";
    public double? TacanDeviation { get; init; }
    public bool? IsTacanCourseTo { get; init; }
    public string TankerAltitude { get; init; } = "";
    public bool IsTankerAltitudeWrong { get; init; }
    public string TrackText { get; init; } = "";
    public bool HasTrack { get; init; }
    public string TrackAnchor { get; init; } = "";
    public string TrackCourse { get; init; } = "";
    public string TrackCourseLabel { get; init; } = "";
    public string TrackLeg { get; init; } = "";
    public string TrackWidth { get; init; } = "";
    public string TrackLevel { get; init; } = "";
    public string TrackSpeed { get; init; } = "";
    public string TrackSideText { get; init; } = "";
    public IReadOnlyList<AarTrackLine> Tracks { get; init; } = [];
    public IReadOnlyList<AarStationMark> Marks { get; init; } = [];
    public string Arrival { get; init; } = "";
    public IReadOnlyList<Item> Queue { get; init; } = [];
    public IReadOnlyList<Item> Tankers { get; init; } = [];
    public IReadOnlyList<Item> Receivers { get; init; } = [];

    public sealed record Item(string Id, string Name, string Detail, string Range, bool IsSelected);

    public static WebAarPanel Create(AarViewModel aar) => new()
    {
        IsTanker = aar.ShowTankerSide,
        IsReceiver = aar.IsAarReceiverCapable,
        HasOperation = aar.HasShownOperation,
        OperationId = aar.ActiveOperationId ?? "",
        NextOperationId = aar.CommittedNextOperationId ?? "",
        StepId = aar.PanelStepId ?? "",
        PartnerTitle = aar.PartnerTitle,
        PartnerDetail = aar.PartnerDetail,
        GiveLeft = aar.GiveLeftText,
        Light = aar.SignalLight.ToString().ToLowerInvariant(),
        IsFlashing = aar.IsSignalFlashing,
        Title = aar.SignalTitle,
        Detail = aar.SignalDetail,
        IsDry = aar.IsDryOperation,
        Call = aar.CallText,
        ShowStep = aar.ShowPanelStep,
        StepText = aar.PanelStepText,
        CanStep = aar.PanelStepCommand.CanExecute(null),
        ShowFuel = aar.ShowFuelFigures,
        ShowPlan = aar.ShowTankerFuelPlan,
        MovedLabel = aar.FuelMovedLabel,
        Moved = aar.FuelMovedText,
        Rate = aar.FuelRateText,
        ThirdLabel = aar.FuelThirdLabel,
        Third = aar.FuelThirdText,
        Progress = aar.FuelProgress,
        Unit = aar.AarFuelUnit,
        CanHold = aar.HoldAarOperationCommand.CanExecute(null),
        CanDisconnect = aar.DisconnectAarOperationCommand.CanExecute(null),
        CanBreakaway = aar.BreakawayAarOperationCommand.CanExecute(null),
        CanReconcile = aar.ReconcileAarOperationCommand.CanExecute(null),
        CanChangeMode = aar.CanChangeOperationMode,
        ModeText = aar.OperationModeButtonText,
        HasNext = aar.HasAarCommittedNext,
        BackToQueueText = aar.BackToQueueText,
        StationText = aar.StationText,
        QueueTitle = aar.QueueTitle,
        AcceptText = aar.AcceptText,
        BreakawayText = aar.BreakawayText,
        HoldText = aar.HoldText,
        DisconnectText = aar.DisconnectText,
        BreakawayOneText = aar.BreakawayOneText,
        ShowBreakawayOne = aar.ShowBreakawayOne,
        MoveStationText = aar.MoveStationText,
        Stations = [.. aar.Stations.Select(tile => new Item(tile.ActionId, $"{tile.Title} {tile.Callsign}", tile.Status, tile.Detail, tile.IsSelected))],
        ShowRequestForm = aar.ShowRequestForm,
        ShowJoin = aar.CanToggleTankerMode && !aar.ShowTankerSide,
        JoinText = aar.TankerButtonText,
        AvailabilityText = aar.AarAvailabilityButtonText,
        UseDry = aar.UseDryHookup,
        RequestText = aar.RequestButtonText,
        RequestedAmount = aar.AarRequestedAmountText,
        PlannedAmount = aar.AarPlannedAmountText,
        Reserve = aar.AarProtectedReserveKgText,
        Status = aar.AarStatusText,
        ShowTacan = aar.ShowTacan,
        TacanChannel = aar.TacanChannel,
        TacanMiles = aar.TacanMiles,
        TacanCard = aar.TacanCardDeg,
        TacanNeedle = aar.TacanNeedleDeg,
        TacanCourse = aar.TacanCourse.ToString("000", CultureInfo.InvariantCulture),
        TacanDeviation = aar.TacanDeviationDeg,
        IsTacanCourseTo = aar.IsTacanCourseTo,
        TankerAltitude = aar.TankerAltitude,
        IsTankerAltitudeWrong = aar.IsTankerAltitudeWrong,
        TrackText = aar.TrackText,
        HasTrack = aar.HasOwnTrack,
        TrackAnchor = aar.TrackAnchorText,
        TrackCourse = aar.TrackCourseText,
        TrackCourseLabel = aar.TrackCourseLabel,
        TrackLeg = aar.TrackLegText,
        TrackWidth = aar.TrackWidthText,
        TrackLevel = aar.TrackLevelText,
        TrackSpeed = aar.TrackSpeedText,
        TrackSideText = aar.TrackSideText,
        Tracks = aar.Tracks,
        Marks = aar.Marks,
        Arrival = aar.ArrivalText,
        Queue = [.. aar.AarPendingRequests.Select(request => new Item(request.RequestId, request.DisplayText, "", request.RangeText, request == aar.SelectedAarRequest))],
        Tankers = Peers(aar.AvailableAarTankers, aar.SelectedAarTanker),
        Receivers = Peers(aar.AvailableAarReceivers, aar.SelectedAarReceiver)
    };

    private static Item[] Peers(IReadOnlyList<AarPeerOption> options, AarPeerOption? selected) =>
        [.. options.Select(option => new Item(option.ParticipantId, option.Callsign, option.AircraftType, option.RangeText, option.ParticipantId == selected?.ParticipantId))];

    /// <summary>
    /// Runs "action:value" and returns an error text, or null. The tablet is up to half a second behind, so the value is what the
    /// button said or the request it was for: a tap on something that has changed since then must not do something else.
    /// A command for one refueling is "action:id:text", because the button can say the same for the next receiver.
    /// </summary>
    public static string? Execute(AarViewModel aar, string command)
    {
        var separator = command.IndexOf(':');
        var action = separator < 0 ? command : command[..separator];
        var value = separator < 0 ? string.Empty : command[(separator + 1)..].Trim();
        switch (action)
        {
            // The emergency button is for whoever is behind the tanker now, so it is never refused.
            case "breakaway": return Run(aar.BreakawayAarOperationCommand);
            case "hold": return RunFor(aar.ActiveOperationId, aar.HoldText, value, aar.HoldAarOperationCommand);
            case "disconnect": return RunFor(aar.ActiveOperationId, aar.DisconnectText, value, aar.DisconnectAarOperationCommand);
            case "breakaway-one": return aar.ShowBreakawayOne ? RunFor(aar.ActiveOperationId, aar.BreakawayOneText, value, aar.BreakawayOneCommand) : Changed;
            case "move-station": return RunFor(aar.ActiveOperationId, aar.MoveStationText, value, aar.MoveStationCommand);
            case "select-station":
                if (aar.Stations.FirstOrDefault(tile => tile.ActionId == value) is not { } pressed) return Changed;
                _ = aar.PressStationAsync(pressed);
                return null;
            case "reconcile": return RunFor(aar.ActiveOperationId, "", value, aar.ReconcileAarOperationCommand);
            case "step": return RunFor(aar.PanelStepId, aar.PanelStepText, value, aar.PanelStepCommand);
            case "operation-mode": return aar.CanChangeOperationMode ? RunFor(aar.ActiveOperationId, aar.OperationModeButtonText, value, aar.ToggleAarTransferModeCommand) : NotPossible;
            case "join": return RunIfSame(aar.TankerButtonText, value, aar.ToggleTankerAvailabilityCommand);
            case "availability": return RunIfSame(aar.AarAvailabilityButtonText, value, aar.ToggleAarAvailabilityCommand);
            case "request": return RunIfSame(aar.RequestButtonText, value, aar.RequestAarCommand);
            case "request-full": return aar.UseDryHookup ? Changed : Run(aar.RequestFullAarCommand);
            case "return-next": return RunFor(aar.CommittedNextOperationId, aar.BackToQueueText, value, aar.ReturnAarCommittedToPendingCommand);
            case "set-plan": return RunFor(aar.ActiveOperationId, "", value, aar.SetAarPlannedOnloadCommand);
            case "set-reserve": return Run(aar.SetAarProtectedReserveCommand);
            case "mode": aar.UseDryHookup = value == "dry"; return null;
            case "unit": aar.AarFuelUnit = value; return null;
            case "requested": aar.AarRequestedAmountText = Amount(value); return null;
            case "planned": aar.AarPlannedAmountText = Amount(value); return null;
            case "reserve": aar.AarProtectedReserveKgText = Amount(value); return null;
            case "track-anchor": aar.TrackAnchorText = value.Length > 60 ? value[..60] : value; return null;
            case "track-course": aar.TrackCourseText = Amount(value); return null;
            case "track-leg": aar.TrackLegText = Amount(value); return null;
            case "track-width": aar.TrackWidthText = Amount(value); return null;
            case "track-level": aar.TrackLevelText = Amount(value); return null;
            case "track-speed": aar.TrackSpeedText = Amount(value); return null;
            case "track-fill": return Run(aar.FillTrackCommand);
            case "track-side": return RunIfSame(aar.TrackSideText, value, aar.ToggleTrackSideCommand);
            case "track-share": return Run(aar.ShareTrackCommand);
            case "track-remove": return Run(aar.RemoveTrackCommand);
            case "select-tanker": return Select(aar.AvailableAarTankers, value, option => aar.SelectedAarTanker = option);
            case "select-receiver": return Select(aar.AvailableAarReceivers, value, option => aar.SelectedAarReceiver = option);
            case "add-receiver": return Select(aar.AvailableAarReceivers, value, option => aar.SelectedAarReceiver = option) ?? Run(aar.AddAarReceiverCommand);
            case "select-request": return ForRequest(aar, value, null);
            case "accept": return ForRequest(aar, value, aar.AcceptAarRequestCommand);
            case "reject": return ForRequest(aar, value, aar.RejectAarRequestCommand);
            case "remove": return ForRequest(aar, value, aar.RemoveAarQueueEntryCommand);
            case "up": return ForRequest(aar, value, aar.MoveAarQueueEntryUpCommand);
            case "down": return ForRequest(aar, value, aar.MoveAarQueueEntryDownCommand);
            case "top": return ForRequest(aar, value, aar.MoveAarQueueEntryTopCommand);
            case "bottom": return ForRequest(aar, value, aar.MoveAarQueueEntryBottomCommand);
            default: return "Unknown refueling command";
        }
    }

    internal const string Changed = "The refueling changed. Check the panel and try again.";
    internal const string NotPossible = "Not possible now";

    // A tablet with Finnish settings types a decimal comma.
    private static string Amount(string value) => (value.Length > 12 ? value[..12] : value).Replace(',', '.');

    internal static string? RunIfSame(string shown, string tapped, RelayCommand command) => shown == tapped ? Run(command) : Changed;

    private static string? RunFor(string? id, string shown, string tapped, RelayCommand command) => tapped == $"{id}:{shown}" ? Run(command) : Changed;

    private static string? Run(RelayCommand command)
    {
        if (!command.CanExecute(null)) return NotPossible;
        command.Execute(null);
        return null;
    }

    private static string? Select(IReadOnlyList<AarPeerOption> options, string id, Action<AarPeerOption> select)
    {
        if (options.FirstOrDefault(option => option.ParticipantId == id) is not { } option) return "Choose an aircraft from the list first";
        select(option);
        return null;
    }

    private static string? ForRequest(AarViewModel aar, string id, RelayCommand? command)
    {
        if (aar.AarPendingRequests.FirstOrDefault(request => request.RequestId == id) is not { } request) return "The request is no longer in the queue";
        aar.SelectedAarRequest = request;
        return command is null ? null : Run(command);
    }
}
