using TacticalDisplay.App.Services;

namespace TacticalDisplay.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly QraService _qraService = new();

    public QraViewModel Qra { get; }

    // The made-up aircraft of Demo are not where the real target is.
    private QraViewModel CreateQra() => new(Settings, _qraService, () => IsDemo ? null : LiveOwnship,
        callsign => IsDemo || IsReplay ? null : _repository.Contacts.FirstOrDefault(contact => string.Equals(contact.Current.Callsign, callsign, StringComparison.OrdinalIgnoreCase))?.Current,
        () => InterceptTargetId, InterceptQraTarget, _runCts.Token);

    private void InterceptQraTarget(string targetId)
    {
        InterceptSelectionArmed = false;
        InterceptTargetId = targetId;
        RefreshPicture();
    }
}
