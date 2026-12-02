Security fix: anyone can cancel anyone's booking. BookingService.cancel(booking_id) must become
cancel(booking_id, actor_id):

- The booking's owner or an admin may cancel it. Any other user gets PermissionDeniedError and the booking stays
  active; an unknown actor gets NotFoundError.
- When an admin cancels someone else's booking, the owner's cancellation notice must say who did it, ending in
  "cancelled by <the admin's name>". The admin gets no notification.
- The CLI cancel command gets a required --as USER option for the acting user. A refused cancel prints
  "error: ..." and exits 1, like other refusals; a missing --as is a usage error (exit 2).
- Update every caller and the existing tests.

Add tests.
