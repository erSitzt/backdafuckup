---
routes: [/infrastructure/kubernetes]
manual: kubernetes#connect-a-cluster
translated-from: 803bcb5c5875
---
# Kubernetes Clusters

Die Cluster, deren Namespaces gesichert werden, wie die Daten jedes Volumes gesichert werden und das Mover-Image, das
die Cluster laden.

## Alle {#everyone}
- Wählen Sie einen Cluster, um seine **Volumes**, **Namespaces**, **Pod volumes**, **Usage numbers** und **Platform** zu
  sehen.
- **Backup of its data** zeigt für jeden PVC, ob seine Daten über einen **snapshot**, als **files** oder gar nicht
  (**objects only**, mit dem Grund) gesichert werden.
- Die Spalte **Connection** zeigt, ob der Agent eines Clusters hinter einem Agenten online oder offline ist.

## Operator {#operator}
- **Rescan** liest die Namespaces, Volumes und Plattformen des Clusters neu.

## Administrator {#administrator}
- **Setup manifest** liefert das YAML, das Sie im Cluster anwenden; **With the restore role** und **With the node agent**
  ändern, was es enthält. Dann **Add cluster**, direkt oder über einen Agenten.
- **Reach it through an agent** stellt einen direkt verbundenen Cluster hinter einen Agenten; Jobs und Restore-Points
  bleiben.
- **Change token** gibt einem direkt verbundenen Cluster ein neues ServiceAccount-Token; **Use direct access** stellt
  einen Cluster hinter seinem Agenten wieder auf direkten Zugriff um.
- **Mover image** legt die Registry fest, aus der die Cluster den Mover laden; **Save and push** lädt es jetzt hoch.
- **Set platforms…** auf dem Reiter **Platform** und **Add Prometheus** auf dem Reiter **Usage numbers** korrigieren die
  Erkennung und ergänzen Größen.
