
namespace SmartCommunity.Reservations
{
    public interface IReservationObserver
    {
        void Update(ReservationSubject subject);
    }
}
