---
routes: [/restore-cluster/{SessionId:guid}]
manual: kubernetes-restore#restore-a-whole-cluster
translated-from: ae8dd31891fc
---
# Restore Cluster

Zuerst die clusterweiten Objekte aus dem Lauf eines Jobs für den ganzen Cluster, dann die Namespaces, die Sie wählen, in
den Cluster, der gesichert wurde, oder in einen anderen.

## Restore operator {#restore-operator}
- Wählen Sie den **Cluster** und ordnen Sie unter **Goes into** die StorageClasses zu, die ihm fehlen.
- Entfernen Sie unter **Namespaces** die Haken bei denen, die Sie nicht wollen; **To look at** listet die Probleme und
  Warnungen jedes Namespaces.
- Ein mit **from** und einem Datum markierter Namespace kommt aus einem älteren Restore-Point, weil sein Backup in diesem
  Lauf fehlgeschlagen ist.
- Webhook-Konfigurationen werden im Log aufgeführt, nicht angelegt. Das Ziel braucht das aktuelle Setup-Manifest mit der
  Restore-Rolle.
