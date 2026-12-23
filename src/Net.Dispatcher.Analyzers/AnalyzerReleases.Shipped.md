## Release 0.10.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
DISP001 | Net.Dispatcher | Warning | A Request has no Handler
DISP002 | Net.Dispatcher | Warning | A Request has more than one Handler
DISP003 | Net.Dispatcher | Warning | A Request does not state who may send it
DISP004 | Net.Dispatcher | Warning | A Handler, a validator or an event handler sends Requests
DISP005 | Net.Dispatcher | Info | An event has no handler in this project
