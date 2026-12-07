---
routes: [/infrastructure/repositories/{Id:guid}]
manual: scale-out#the-scale-out-page
translated-from: 5bd01df12abb
---
# Scale-out Repository

Die Extents eines Scale-out-Repositorys, die Ketten darauf und wohin neue Ketten gehen.

## Alle {#everyone}
- **Extents** zeigt den Zustand, den freien Platz und die Ketten jedes Extents; **Chains** zeigt, auf welchen Extent die
  neuen Daten jeder Kette gehen und warum.

## Administrator {#administrator}
- **Add extent** fügt ein Verzeichnis auf einem anderen Volume hinzu; neue Ketten können sofort dorthin gehen.
- **Rebalance…** zeigt zuerst einen Plan: welche Ketten wohin umziehen würden und den freien Platz jedes Extents danach.
- Das Menü eines Extents (**⋮**) versiegelt ihn, versetzt ihn in Wartung oder räumt ihn; das Menü einer Kette
  verschiebt sie auf einen anderen Extent.
- **Settings** legt den Platz fest, der für neue Ketten frei bleibt, und das Zeitfenster des automatischen
  Rebalancings.
