---
audience: [administrator]
group: administration
order: 70
---
# Monitoring with Prometheus

The backup server serves Prometheus metrics at `https://<server>:9555/metrics`: the result of every VM's last backup,
the space of repositories and storages, the state of agents and proxies, and much more. It only answers the scrape and
sends nothing anywhere.

This chapter is for administrators who run Prometheus. You need:
- a Prometheus that reaches the backup server on TCP port 9555;
- an API token with the access **Metrics only (Prometheus reads /metrics)**.

## Create a metrics token

1. Open **Administration → API Tokens** and select **New token**.
2. **Name:** what uses it, for example `prometheus`.
3. **Access:** choose **Metrics only (Prometheus reads /metrics)**.
4. **Expires:** choose **never**, or an expiry you will renew.
5. Select **Create** and copy the token (`bdfu_…`). It is shown only once.

A metrics token reads `/metrics` and nothing else. The metric labels name VMs, jobs, pools, storages and repositories,
so treat the token like any other credential. Signed-in users with a global role and their full API tokens may read
`/metrics` too; roles on object groups alone may not. See [API and API tokens](api.md).

## Trust the server's certificate

Prometheus verifies the server's certificate. The server uses its own self-signed certificate unless you configured one
of your own. Give Prometheus that certificate as the certificate authority:

```bash
openssl s_client -connect backup01.example.com:9555 -servername backup01.example.com </dev/null 2>/dev/null \
  | openssl x509 > backdafuckup-server.pem
openssl x509 -in backdafuckup-server.pem -noout -subject -ext subjectAltName -enddate
```

The second command shows the names and the expiry: check them. The server issues a new certificate shortly before the
old one expires (after 5 years) and when its host name changes; replace the file then. A certificate from your own
certificate authority avoids this step (see [Configuration reference](configuration.md)); point Prometheus at that
authority instead.

## Configure the scrape

For Prometheus with a configuration file, put the token into a file of its own (nothing else in it) and add:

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

- Keep the job name `backdafuckup`: the alert rules expect it.
- 60 seconds match how often the server refreshes most of its values. A scrape never waits for the database or a pool:
  it reads the last values.

For the Prometheus Operator, store the token and the certificate in a Secret, and create a `ScrapeConfig` with the same
settings: job name `backdafuckup`, scheme HTTPS, path `/metrics`, the token as bearer authorization from the Secret, the
certificate as TLS certificate authority from the Secret, and the server's name as TLS server name.

```bash
kubectl -n monitoring create secret generic backdafuckup-scrape \
  --from-literal=token='bdfu_…' \
  --from-file=ca.pem=backdafuckup-server.pem
```

How often the server reads its catalog and the pools, and whether it serves metrics at all, is set in the server's
configuration (see [Configuration reference](configuration.md)).

## Alert rules and dashboard

The folder `deploy/monitoring` of the backdafuckup source repository holds:
- the alert rules as a rule group for `rule_files:` (`backdafuckup.rules.yml`) and as a `PrometheusRule` for the
  Prometheus Operator (`prometheusrule.yaml`);
- a Grafana dashboard (`grafana-dashboard.json`): import it in Grafana and choose your Prometheus data source.

The rules contain these alerts:

| Area | Alert | Fires when |
|---|---|---|
| Server | BackdafuckupDown | Prometheus cannot read `/metrics` for 10 minutes |
| Backups | BackdafuckupVmBackupFailed | a VM's last backup attempt failed |
| Backups | BackdafuckupVmStale | a VM missed a scheduled backup |
| Backups | BackdafuckupVmWithoutRestorePoint | a VM is in a job for more than a day without a restore point |
| Backups | BackdafuckupSqlLogBackupLate | a SQL Server log backup is late by more than twice the interval |
| Sources | BackdafuckupStorageBelowMinimum, BackdafuckupStorageLow | a pool's storage has less free space than backups need for snapshots, or less than twice that |
| Sources | BackdafuckupSnapshotLeftOver, BackdafuckupCleanupPending | a backup snapshot is older than 6 hours, or its cleanup has waited for 2 hours |
| Sources | BackdafuckupPoolUnreadable | a pool cannot be read for 15 minutes |
| Sources | BackdafuckupTransportFallback | disks were read with the HTTP export instead of NBD |
| Repositories | BackdafuckupRepositoryLow | a repository has less than 10 % free |
| Repositories | BackdafuckupScaleOutNoRoom, BackdafuckupExtentOffline, BackdafuckupEvacuationStuck | no extent that takes new chains has 10 % free; an extent is offline; an evacuation moved nothing for 6 hours |
| Repositories | BackdafuckupRepositoryDiskDown | a proxy's repository disk is not usable for 10 minutes |
| Agents and proxies | BackdafuckupAgentOffline | guest agents have had no contact for 2 hours |
| Agents and proxies | BackdafuckupProxyDisconnected, BackdafuckupProxyDisksOpenWhileIdle | a backup proxy is gone for 15 minutes; a proxy holds disks while no session runs |
| Agents and proxies | BackdafuckupClusterAgentDisconnected, BackdafuckupTapeAgentDisconnected | the agent of a Kubernetes cluster, or a tape agent, is gone for 15 minutes |
| Copies and tape | BackdafuckupCopyLagging, BackdafuckupCopyJobFailed | a copy job is more than two days behind, or failed |
| Copies and tape | BackdafuckupTapeNoUsableMedia, BackdafuckupTapeJobFailed, BackdafuckupTapeOperatorWaiting | a media pool has no tape to write to; a tape job failed; a session waits 30 minutes for a cartridge |
| Storage snapshots | BackdafuckupArrayReaderMismatch, BackdafuckupArrayReaderSwitchedOff | a disk read from an array snapshot differed; the reader is switched off |
| Storage snapshots | BackdafuckupArrayLeftovers, BackdafuckupArrayFallbacks | snapshots of backdafuckup on an array that no session uses; VMs were read from their VM snapshots instead |
| Instant recovery | BackdafuckupInstantRecoveryLongRunning, BackdafuckupInstantRecoveryOverlayAlmostFull, BackdafuckupInstantRecoveryOverlayVolumeLow, BackdafuckupInstantRecoveryNoIo, BackdafuckupInstantRecoveryMigrationFailed | an instant recovery runs for more than a day, nears its write limit, runs out of space on the server, gets no I/O from its host, or failed to migrate |
| Kubernetes | BackdafuckupClusterSnapshotLongLived | volume snapshots lived for more than 2 hours |

Each alert's description says what to check. Start with the critical ones (a failed backup, a repository disk down, an
offline extent, a reader mismatch) if you do not want them all.

## Important metrics

All metrics start with `bdfu_`. `pool` is the name of a pool or vCenter connection, `storage` a storage repository or
datastore.

| Purpose | Metrics | What they tell you |
|---|---|---|
| Did every VM get its backup? | `bdfu_vm_last_backup_result`, `bdfu_vm_stale`, `bdfu_vm_no_restore_point`, `bdfu_vm_last_backup_timestamp_seconds`, `bdfu_vm_restore_points` | Per VM and job, with the same rules as **Backups & Restore**. Kubernetes namespaces count like VMs. |
| Sessions | `bdfu_sessions_total`, `bdfu_session_duration_seconds`, `bdfu_sessions_running`, `bdfu_sessions_queued` | Finished sessions by kind and result, and what runs and waits now. |
| Throughput | `bdfu_backup_disk_bytes_total`, `bdfu_backup_disk_read_seconds_total`, `bdfu_restore_bytes_total` | Bytes read, unchanged, empty, already stored, new and stored; read bytes divided by read time is the throughput. |
| Full reads | `bdfu_backup_full_reads_total`, `bdfu_transport_fallbacks_total` | Disks read in full, with the reason (first backup, active full, change tracking reset, …); disks read with the HTTP export instead of NBD. |
| Snapshots | `bdfu_snapshot_duration_seconds`, `bdfu_guest_writes_held_seconds`, `bdfu_pool_snapshots`, `bdfu_pool_snapshot_oldest_seconds`, `bdfu_artifacts_pending` | How long snapshots and guest freezes take, snapshots in each pool (ours or others), and cleanups still pending. |
| Pool storage | `bdfu_storage_size_bytes`, `bdfu_storage_used_bytes`, `bdfu_storage_min_free_ratio`, `bdfu_pool_poll_success` | Space of each storage, the free share below which backups refuse to snapshot, and whether the pool could be read. |
| Repositories | `bdfu_repository_size_bytes`, `bdfu_repository_free_bytes`, `bdfu_repository_stored_bytes`, `bdfu_repository_restore_points`, `bdfu_repository_unused_bytes`, `bdfu_repository_packing_unfinished` | Space of each repository, what its restore points store, unused space left after the last cleanup, and conversions still packing. |
| Scale-out | `bdfu_repository_extent_state`, `bdfu_scaleout_free_bytes`, `bdfu_scaleout_max_free_ratio`, `bdfu_repository_move_bytes_total` | Each extent's state, the free space for new chains, and the bytes moves copied. |
| Copy jobs | `bdfu_copy_pending_restore_points`, `bdfu_copy_lag_seconds`, `bdfu_copy_bytes_total` | Restore points not copied yet, how long the oldest has waited, and what copies sent. |
| SQL Server | `bdfu_sql_last_log_backup_timestamp_seconds`, `bdfu_sql_log_backup_interval_seconds` | The newest log backup of each database, and the job's interval. |
| Agents and proxies | `bdfu_agents`, `bdfu_agent_last_contact_timestamp_seconds`, `bdfu_proxy_connected`, `bdfu_proxy_open_disks`, `bdfu_proxy_repository_disk_up`, `bdfu_k8s_agent_connected`, `bdfu_tape_agent_connected` | Guest agents online and offline, proxies and other agents connected, disks open through proxies, and repository disks that work. |
| Storage snapshots | `bdfu_array_fallback_total`, `bdfu_array_verify_total`, `bdfu_array_leftovers`, `bdfu_array_reader_tripped` | VMs read the usual way instead (with the reason), the checks of disks read from array snapshots, leftovers on the array, and readers switched off. |
| Instant recovery | `bdfu_instant_recovery_sessions`, `bdfu_instant_recovery_age_seconds`, `bdfu_instant_recovery_overlay_bytes`, `bdfu_instant_recovery_overlay_limit_bytes`, `bdfu_instant_recovery_overlay_free_bytes`, `bdfu_instant_recovery_last_io_timestamp_seconds`, `bdfu_instant_recovery_migrations_total` | Running instant recoveries, how long they run, what their VMs wrote against the limit, free space for that on the server, the last I/O of the host, and migrations. |
| Kubernetes | `bdfu_k8s_snapshot_lifetime_seconds`, `bdfu_k8s_hooks_total` | How long volume snapshots existed, and backup hooks by result. |
| Tape | `bdfu_tape_written_bytes_total`, `bdfu_tape_media`, `bdfu_tape_pool_usable_media`, `bdfu_tape_operator_requests_pending` | Bytes written to tape, tapes by state, tapes each pool can write to now, and requests waiting for a person. |

The server also exports the usual metrics of its runtime, its web server and its database connections.
