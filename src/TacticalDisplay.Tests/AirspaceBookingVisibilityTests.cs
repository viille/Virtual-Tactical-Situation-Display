using TacticalDisplay.Core.Models;
using Xunit;

namespace TacticalDisplay.Tests;

public sealed class AirspaceBookingVisibilityTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Resolve_IncludesUpcomingThroughThreeHourBoundaryOnly()
    {
        Assert.True(Resolve(Now.AddHours(2)).IsUpcoming);
        Assert.True(Resolve(Now.AddHours(3)).IsUpcoming);
        Assert.False(AirspaceBookingVisibility.Resolve(Area(Reservation(Now.AddHours(3).AddTicks(1), Now.AddHours(4))), Now, true)!.IsUpcoming);
        Assert.False(AirspaceBookingVisibility.Resolve(Area(Reservation(Now.AddMinutes(-2), Now.AddTicks(-1))), Now, true)!.IsUpcoming);
        Assert.False(AirspaceBookingVisibility.Resolve(Area(Reservation(Now.AddHours(1), Now.AddHours(1))), Now, true)!.IsUpcoming);
        var cancelled = Reservation(Now.AddHours(1), Now.AddHours(2)) with { IsCancelled = true };
        Assert.False(AirspaceBookingVisibility.Resolve(Area(cancelled), Now, true)!.IsUpcoming);
    }

    [Fact]
    public void Resolve_UsesEarliestUpcomingBookingAndHidesItWhenDisabled()
    {
        var late = Reservation(Now.AddHours(2), Now.AddHours(2).AddMinutes(30));
        var early = Reservation(Now.AddHours(1), Now.AddHours(1).AddMinutes(30));
        var area = Area(late, early);

        var visible = AirspaceBookingVisibility.Resolve(area, Now, true);
        Assert.NotNull(visible);
        Assert.True(visible.IsUpcoming);
        Assert.Equal(early.StartUtc, visible.ReservationStartUtc);

        var hidden = AirspaceBookingVisibility.Resolve(area, Now, false);
        Assert.NotNull(hidden);
        Assert.False(hidden.IsUpcoming);
    }

    [Fact]
    public void Resolve_PrefersActiveBookingAndThenMovesToNextBooking()
    {
        var active = Reservation(Now.AddMinutes(-10), Now.AddMinutes(10));
        var later = Reservation(Now.AddMinutes(20), Now.AddMinutes(40));
        var area = Area(active, later);

        var duringActive = AirspaceBookingVisibility.Resolve(area, Now, true);
        Assert.NotNull(duringActive);
        Assert.True(duringActive.IsActive);
        Assert.False(duringActive.IsUpcoming);

        var atNextStart = AirspaceBookingVisibility.Resolve(area, later.StartUtc!.Value, true);
        Assert.NotNull(atNextStart);
        Assert.True(atNextStart.IsActive);
        Assert.False(atNextStart.IsUpcoming);

        var afterActive = AirspaceBookingVisibility.Resolve(area, Now.AddMinutes(10).AddTicks(1), true);
        Assert.NotNull(afterActive);
        Assert.False(afterActive.IsActive);
        Assert.True(afterActive.IsUpcoming);
        Assert.Equal(later.StartUtc, afterActive.ReservationStartUtc);
    }

    private static AirspaceArea Resolve(DateTimeOffset start) =>
        AirspaceBookingVisibility.Resolve(Area(Reservation(start, start.AddMinutes(30))), Now, true)!;

    private static AirspaceArea Area(params AirspaceReservation[] reservations) =>
        new("TRA 1", "TRA", null, null, false, null, null, [], Reservations: reservations);

    private static AirspaceReservation Reservation(DateTimeOffset start, DateTimeOffset end) =>
        new(null, null, [], start, end, false);
}
