Some members block rooms all day. Add a daily quota: a member may hold at most 4 hours of bookings per calendar
day.

- Add daily_quota_minutes: int | None = 240 to BookingPolicy (None turns the quota off).
- When a member books, add up the durations of the bookings they currently hold, in any room, whose start falls
  on the same calendar day as the new booking's start. Both days are taken in the local time of the room being
  booked. If the new booking would bring the total above the quota, refuse it with PolicyError whose code is
  "daily_quota". A refused booking is not stored and sends no notification.
- Admins are exempt.

Add tests.
