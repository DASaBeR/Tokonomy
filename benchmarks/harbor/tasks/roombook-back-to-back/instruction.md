Bug: back-to-back bookings are rejected. To reproduce: book Atlas on 2026-12-02 from 10:00 to 11:00 local time,
then try to book it from 11:00 to 12:00. The second booking raises ConflictError, although the room is free then.
A booking that starts exactly when another ends, or ends exactly when another starts, must be accepted.
Bookings that really overlap must still be refused. BookingService.find_free_slots has the same problem: it
must offer a slot that ends exactly when a booking starts, or starts exactly when one ends. Add regression tests.
