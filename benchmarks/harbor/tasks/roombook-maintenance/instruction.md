Facilities need to take rooms out of service for maintenance.

- BookingService.schedule_maintenance(room_id, start, end, reason, actor_id) creates a maintenance window and
  returns it. Only admins may do this; anyone else gets PermissionDeniedError, an unknown user or room
  NotFoundError, and a window that does not end after it starts ValidationError.
- BookingService.maintenance_for_room(room_id) returns the room's windows ordered by start. A window has at least
  room_id, start, end and reason.
- Windows are stored in the database like bookings, so they survive a restart.
- A new booking that overlaps a window is refused with MaintenanceError, a new subclass of BookingError in
  roombook/errors.py. find_free_slots must not offer slots that overlap a window.
- Existing bookings that overlap a newly scheduled window need to be handled appropriately.

Add tests.
