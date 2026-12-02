Facilities keep a spreadsheet of standing bookings and want to load it into roombook. They export it from Excel
as CSV; samples/bookings_export.csv is a real export. Add bulk import:

- New module roombook/importer.py with import_bookings(service, path, partial=False) -> ImportResult.
  ImportResult has imported (list of the Booking objects created) and errors (list of ImportErrorRow).
  ImportErrorRow has line (int, the line number in the file; the header is line 1) and message (str).
- Columns: room, user, start, end, title (title may be empty). start and end are wall-clock times in the room's
  own local time, formatted "YYYY-MM-DD HH:MM".
- Every row goes through exactly the same checks as BookingService.book: known room and user, the booking rules,
  and conflicts, both with existing bookings and with valid rows earlier in the same file. A row that cannot be
  read (wrong number of fields, unparseable time) is an error on its line, not a crash.
- By default the import is all-or-nothing: if any row fails, nothing is booked, imported is empty, no
  notifications are sent, and errors lists every failing row. With partial=True the valid rows are booked (each
  with its normal confirmation notification) and the failing rows are reported.
- CLI: python -m roombook import-csv PATH [--partial] prints one line per failing row as "line N: <message>",
  then "imported K booking(s)". Exit code 1 if any row failed, otherwise 0.

Add tests.
