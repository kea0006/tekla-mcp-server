# PLAN kea — known open defects

## temporaryView: the zoom is not applied in the temporary view (known, parked)

- Seen on model 91266 V5 with kea.7 (Kamel, 2026-12-19): with `temporaryView=true` and `box`, the
  temporary view ended at **zoomFactor 27.8** where the same box gives **12.6** — the picture is
  about 2.2× too wide.
- kea.6 was worse (zoomFactor 71, whole model); the kea.7 settle + retry improved it but does not
  fix it.
- Parked at Kamel's request (2026-12-19): no more time on it for now.
- Since kea.8 the capture warns when the zoom Tekla ended at differs by more than 1.6× from the
  zoom that frames the box (`expectedZoomFactor` / `obtainedZoomFactor` in the answer).
- Workaround: capture in a user view (`activateView=true` for a covered one) — box framing works
  there.
- Lead for later: `View.CreateSnapshot` (2026) or zooming after `ShowView` with a longer wait.
