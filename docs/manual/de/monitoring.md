---
audience: [administrator]
group: administration
order: 70
translated-from: a5238d5d55eb
---
# Monitoring mit Prometheus

Der Backup-Server stellt unter `https://<server>:9555/metrics` Prometheus-Metriken bereit: das Ergebnis des letzten
Backups jeder VM, den Platz von Repositories und Speichern, den Zustand von Agenten und Proxys und vieles mehr. Er
beantwortet nur den Scrape und sendet nichts irgendwohin.

Dieses Kapitel ist für Administratoren, die Prometheus betreiben. Sie brauchen:
- ein Prometheus, das den Backup-Server auf TCP-Port 9555 erreicht;
- ein API-Token mit dem Zugriff **Metrics only (Prometheus reads /metrics)**.

## Ein Metrik-Token anlegen {#create-a-metrics-token}

1. Öffnen Sie **Administration → API Tokens** und wählen Sie **New token**.
2. **Name:** was es nutzt, zum Beispiel `prometheus`.
3. **Access:** Wählen Sie **Metrics only (Prometheus reads /metrics)**.
4. **Expires:** Wählen Sie **never** oder ein Ablaufdatum, zu dem Sie es erneuern.
5. Wählen Sie **Create** und kopieren Sie das Token (`bdfu_…`). Es wird nur einmal angezeigt.

Ein Metrik-Token liest `/metrics` und sonst nichts. Die Metrik-Labels nennen VMs, Jobs, Pools, Speicher und
Repositories; behandeln Sie das Token deshalb wie alle anderen Zugangsdaten. Angemeldete Benutzer mit einer globalen
Rolle und ihre Tokens mit vollem API-Zugriff dürfen `/metrics` ebenfalls lesen; Rollen nur auf Objektgruppen dürfen es
nicht. Siehe [API und API-Tokens](api.md).

## Dem Zertifikat des Servers vertrauen {#trust-the-servers-certificate}

Prometheus prüft das Zertifikat des Servers. Der Server verwendet sein eigenes selbstsigniertes Zertifikat, sofern Sie
kein eigenes konfiguriert haben. Geben Sie Prometheus dieses Zertifikat als Zertifizierungsstelle:

```bash
openssl s_client -connect backup01.example.com:9555 -servername backup01.example.com </dev/null 2>/dev/null \
  | openssl x509 > backdafuckup-server.pem
openssl x509 -in backdafuckup-server.pem -noout -subject -ext subjectAltName -enddate
```

Der zweite Befehl zeigt die Namen und das Ablaufdatum: Prüfen Sie sie. Der Server stellt kurz vor Ablauf des alten
Zertifikats (nach 5 Jahren) und wenn sich sein Hostname ändert ein neues aus; ersetzen Sie dann die Datei. Ein
Zertifikat Ihrer eigenen Zertifizierungsstelle erspart diesen Schritt (siehe
[Konfigurationsreferenz](configuration.md)); verweisen Sie Prometheus dann stattdessen auf diese Zertifizierungsstelle.

## Das Scrapen konfigurieren {#configure-the-scrape}

Für Prometheus mit einer Konfigurationsdatei legen Sie das Token in eine eigene Datei (sonst nichts darin) und fügen
hinzu:

```yaml
scrape_configs:
  - job_name: backdafuckup
    scheme: https
    metrics_path: /metrics
    scrape_interval: 60s
    scrape_timeout: 30s
    authorization:
      type: Bearer
      credentials_file: /etc/prometheus/secrets/backdafuckup-token
    tls_config:
      ca_file: /etc/prometheus/secrets/backdafuckup-server.pem
    static_configs:
      - targets: ["backup01.example.com:9555"]
```

- Behalten Sie den Job-Namen `backdafuckup`: Die Alarmregeln erwarten ihn.
- 60 Sekunden passen dazu, wie oft der Server die meisten seiner Werte aktualisiert. Ein Scrape wartet nie auf die
  Datenbank oder einen Pool: Er liest die letzten Werte.

Für den Prometheus Operator legen Sie das Token und das Zertifikat in einem Secret ab und legen eine `ScrapeConfig` mit
denselben Einstellungen an: Job-Name `backdafuckup`, Schema HTTPS, Pfad `/metrics`, das Token als Bearer-Autorisierung
aus dem Secret, das Zertifikat als TLS-Zertifizierungsstelle aus dem Secret und den Namen des Servers als
TLS-Servername.

```bash
kubectl -n monitoring create secret generic backdafuckup-scrape \
  --from-literal=token='bdfu_…' \
  --from-file=ca.pem=backdafuckup-server.pem
```

Wie oft der Server seinen Katalog und die Pools liest und ob er überhaupt Metriken bereitstellt, wird in der
Konfiguration des Servers eingestellt (siehe [Konfigurationsreferenz](configuration.md)).

## Alarmregeln und Dashboard {#alert-rules-and-dashboard}

Der Ordner `deploy/monitoring` des Quellcode-Repositorys von backdafuckup enthält:
- die Alarmregeln als Regelgruppe für `rule_files:` (`backdafuckup.rules.yml`) und als `PrometheusRule` für den
  Prometheus Operator (`prometheusrule.yaml`);
- ein Grafana-Dashboard (`grafana-dashboard.json`): Importieren Sie es in Grafana und wählen Sie Ihre
  Prometheus-Datenquelle.

Die Regeln enthalten diese Alarme:

| Bereich | Alarm | Löst aus, wenn |
|---|---|---|
| Server | BackdafuckupDown | Prometheus `/metrics` 10 Minuten lang nicht lesen kann |
| Backups | BackdafuckupVmBackupFailed | der letzte Backup-Versuch einer VM fehlgeschlagen ist |
| Backups | BackdafuckupVmStale | eine VM ein geplantes Backup verpasst hat |
| Backups | BackdafuckupVmWithoutRestorePoint | eine VM seit mehr als einem Tag in einem Job ist, ohne einen Restore-Point zu haben |
| Backups | BackdafuckupSqlLogBackupLate | ein SQL-Server-Log-Backup um mehr als das Doppelte des Intervalls zu spät ist |
| Quellen | BackdafuckupStorageBelowMinimum, BackdafuckupStorageLow | der Speicher eines Pools weniger freien Platz hat, als Backups für Snapshots brauchen, oder weniger als das Doppelte davon |
| Quellen | BackdafuckupSnapshotLeftOver, BackdafuckupCleanupPending | ein Backup-Snapshot älter als 6 Stunden ist oder sein Aufräumen seit 2 Stunden wartet |
| Quellen | BackdafuckupPoolUnreadable | ein Pool 15 Minuten lang nicht gelesen werden kann |
| Quellen | BackdafuckupTransportFallback | Datenträger mit dem HTTP-Export statt mit NBD gelesen wurden |
| Repositories | BackdafuckupRepositoryLow | ein Repository weniger als 10 % frei hat |
| Repositories | BackdafuckupScaleOutNoRoom, BackdafuckupExtentOffline, BackdafuckupEvacuationStuck | kein Extent, der neue Ketten nimmt, 10 % frei hat; ein Extent offline ist; ein Räumen 6 Stunden lang nichts verschoben hat |
| Repositories | BackdafuckupRepositoryDiskDown | ein Repository-Datenträger eines Proxys 10 Minuten lang nicht nutzbar ist |
| Agenten und Proxys | BackdafuckupAgentOffline | Gast-Agenten seit 2 Stunden keinen Kontakt hatten |
| Agenten und Proxys | BackdafuckupProxyDisconnected, BackdafuckupProxyDisksOpenWhileIdle | ein Backup-Proxy seit 15 Minuten weg ist; ein Proxy Datenträger hält, während keine Session läuft |
| Agenten und Proxys | BackdafuckupClusterAgentDisconnected, BackdafuckupTapeAgentDisconnected | der Agent eines Kubernetes-Clusters oder ein Tape-Agent seit 15 Minuten weg ist |
| Kopien und Tape | BackdafuckupCopyLagging, BackdafuckupCopyJobFailed | ein Copy-Job mehr als zwei Tage im Rückstand oder fehlgeschlagen ist |
| Kopien und Tape | BackdafuckupTapeNoUsableMedia, BackdafuckupTapeJobFailed, BackdafuckupTapeOperatorWaiting | ein Media-Pool kein Tape zum Beschreiben hat; ein Tape-Job fehlgeschlagen ist; eine Session 30 Minuten auf eine Kassette wartet |
| Storage-Snapshots | BackdafuckupArrayReaderMismatch, BackdafuckupArrayReaderSwitchedOff | ein aus einem Array-Snapshot gelesener Datenträger abwich; der Reader ausgeschaltet ist |
| Storage-Snapshots | BackdafuckupArrayLeftovers, BackdafuckupArrayFallbacks | Snapshots von backdafuckup auf einem Array liegen, die keine Session nutzt; VMs stattdessen aus ihren VM-Snapshots gelesen wurden |
| Instant Recovery | BackdafuckupInstantRecoveryLongRunning, BackdafuckupInstantRecoveryOverlayAlmostFull, BackdafuckupInstantRecoveryOverlayVolumeLow, BackdafuckupInstantRecoveryNoIo, BackdafuckupInstantRecoveryMigrationFailed | eine Instant Recovery länger als einen Tag läuft, sich ihrem Schreiblimit nähert, auf dem Server keinen Platz mehr hat, keine E/A von ihrem Host bekommt oder nicht migriert werden konnte |
| Kubernetes | BackdafuckupClusterSnapshotLongLived | Volume-Snapshots länger als 2 Stunden bestanden |

Die Beschreibung jedes Alarms sagt, was zu prüfen ist. Beginnen Sie mit den kritischen (ein fehlgeschlagenes Backup, ein
ausgefallener Repository-Datenträger, ein Extent offline, eine Abweichung eines Readers), wenn Sie nicht alle wollen.

## Wichtige Metriken {#important-metrics}

Alle Metriken beginnen mit `bdfu_`. `pool` ist der Name einer Pool- oder vCenter-Verbindung, `storage` ein
Storage-Repository oder Datastore.

| Zweck | Metriken | Was sie Ihnen sagen |
|---|---|---|
| Hat jede VM ihr Backup bekommen? | `bdfu_vm_last_backup_result`, `bdfu_vm_stale`, `bdfu_vm_no_restore_point`, `bdfu_vm_last_backup_timestamp_seconds`, `bdfu_vm_restore_points` | Pro VM und Job, nach denselben Regeln wie **Backups & Restore**. Kubernetes-Namespaces zählen wie VMs. |
| Sessions | `bdfu_sessions_total`, `bdfu_session_duration_seconds`, `bdfu_sessions_running`, `bdfu_sessions_queued` | Beendete Sessions nach Art und Ergebnis und was gerade läuft und wartet. |
| Durchsatz | `bdfu_backup_disk_bytes_total`, `bdfu_backup_disk_read_seconds_total`, `bdfu_restore_bytes_total` | Bytes gelesen, unverändert, leer, schon gespeichert, neu und gespeichert; gelesene Bytes geteilt durch die Lesezeit ergeben den Durchsatz. |
| Vollständiges Lesen | `bdfu_backup_full_reads_total`, `bdfu_transport_fallbacks_total` | Vollständig gelesene Datenträger mit dem Grund (erstes Backup, Active Full, zurückgesetzte Änderungsverfolgung, …); mit dem HTTP-Export statt mit NBD gelesene Datenträger. |
| Snapshots | `bdfu_snapshot_duration_seconds`, `bdfu_guest_writes_held_seconds`, `bdfu_pool_snapshots`, `bdfu_pool_snapshot_oldest_seconds`, `bdfu_artifacts_pending` | Wie lange Snapshots und das Einfrieren der Gäste dauern, Snapshots in jedem Pool (unsere oder fremde) und noch ausstehende Aufräumarbeiten. |
| Pool-Speicher | `bdfu_storage_size_bytes`, `bdfu_storage_used_bytes`, `bdfu_storage_min_free_ratio`, `bdfu_pool_poll_success` | Platz jedes Speichers, der freie Anteil, unter dem Backups keinen Snapshot machen, und ob der Pool gelesen werden konnte. |
| Repositories | `bdfu_repository_size_bytes`, `bdfu_repository_free_bytes`, `bdfu_repository_stored_bytes`, `bdfu_repository_restore_points`, `bdfu_repository_unused_bytes`, `bdfu_repository_packing_unfinished` | Platz jedes Repositorys, was seine Restore-Points speichern, ungenutzter Platz nach dem letzten Aufräumlauf und Umstellungen, die noch packen. |
| Scale-out | `bdfu_repository_extent_state`, `bdfu_scaleout_free_bytes`, `bdfu_scaleout_max_free_ratio`, `bdfu_repository_move_bytes_total` | Der Zustand jedes Extents, der freie Platz für neue Ketten und die Bytes, die Verschiebungen kopiert haben. |
| Copy-Jobs | `bdfu_copy_pending_restore_points`, `bdfu_copy_lag_seconds`, `bdfu_copy_bytes_total` | Noch nicht kopierte Restore-Points, wie lange der älteste gewartet hat, und was Kopien gesendet haben. |
| SQL Server | `bdfu_sql_last_log_backup_timestamp_seconds`, `bdfu_sql_log_backup_interval_seconds` | Das neueste Log-Backup jeder Datenbank und das Intervall des Jobs. |
| Agenten und Proxys | `bdfu_agents`, `bdfu_agent_last_contact_timestamp_seconds`, `bdfu_proxy_connected`, `bdfu_proxy_open_disks`, `bdfu_proxy_repository_disk_up`, `bdfu_k8s_agent_connected`, `bdfu_tape_agent_connected` | Gast-Agenten online und offline, verbundene Proxys und andere Agenten, über Proxys geöffnete Datenträger und funktionierende Repository-Datenträger. |
| Storage-Snapshots | `bdfu_array_fallback_total`, `bdfu_array_verify_total`, `bdfu_array_leftovers`, `bdfu_array_reader_tripped` | Stattdessen auf dem üblichen Weg gelesene VMs (mit dem Grund), die Prüfungen von aus Array-Snapshots gelesenen Datenträgern, Überbleibsel auf dem Array und ausgeschaltete Reader. |
| Instant Recovery | `bdfu_instant_recovery_sessions`, `bdfu_instant_recovery_age_seconds`, `bdfu_instant_recovery_overlay_bytes`, `bdfu_instant_recovery_overlay_limit_bytes`, `bdfu_instant_recovery_overlay_free_bytes`, `bdfu_instant_recovery_last_io_timestamp_seconds`, `bdfu_instant_recovery_migrations_total` | Laufende Instant Recoveries, wie lange sie laufen, was ihre VMs im Verhältnis zum Limit geschrieben haben, freier Platz dafür auf dem Server, die letzte E/A des Hosts und Migrationen. |
| Kubernetes | `bdfu_k8s_snapshot_lifetime_seconds`, `bdfu_k8s_hooks_total` | Wie lange Volume-Snapshots bestanden und Backup-Hooks nach Ergebnis. |
| Tape | `bdfu_tape_written_bytes_total`, `bdfu_tape_media`, `bdfu_tape_pool_usable_media`, `bdfu_tape_operator_requests_pending` | Auf Tape geschriebene Bytes, Tapes nach Zustand, Tapes, die jeder Pool jetzt beschreiben kann, und Anfragen, die auf eine Person warten. |

Der Server exportiert außerdem die üblichen Metriken seiner Laufzeitumgebung, seines Webservers und seiner
Datenbankverbindungen.
