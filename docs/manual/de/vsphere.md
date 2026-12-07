---
audience: [administrator]
group: back-up
order: 12
translated-from: 600f7363933f
---
# VMware vSphere

backdafuckup sichert die VMs eines vCenter Servers und stellt VMs dort wieder her. Es liest und schreibt die Datenträger
über einen Backup-Proxy: eine kleine Linux-VM im vCenter, an die jeder Datenträger angehängt wird, während er gelesen
wird ([HotAdd](glossary.md#hotadd)). Der Backup-Server braucht keine VMware-Software.

Sie brauchen die Rolle Administrator und:
- vCenter Server 7.0 oder neuer. Ein einzelner ESXi-Host reicht nicht: Snapshots, Änderungsverfolgung und HotAdd
  brauchen vCenter. Die Lizenz muss die vSphere-API erlauben (das kostenlose ESXi tut das nicht).
- Ein vCenter-Single-Sign-on-Konto (SSO) mit den Berechtigungen, die in [Konten und Berechtigungen](permissions.md)
  aufgeführt sind.
- Mindestens eine Linux-VM im vCenter als Backup-Proxy, siehe [Einen Backup-Proxy einrichten](#set-up-a-backup-proxy).
- VMs mit virtueller Hardware-Version 7 oder neuer, für die Änderungsverfolgung. VMware Tools in den VMs für die
  Gastverarbeitung ohne den Agenten, für die Installation des Agenten über die Tools und für die Adressen der Gäste.
- Netzwerkwege vom Backup-Server zum vCenter und zu den ESXi-Hosts und vom Proxy zum Backup-Server. Die Ports stehen in
  [Voraussetzungen und Netzwerk-Ports](requirements.md).

## Ein vCenter hinzufügen {#add-a-vcenter}

1. Öffnen Sie **Sources → Virtualization** und wählen Sie **Add pool or vCenter**.
2. Wählen Sie **VMware vCenter**.
3. Geben Sie unter **Host name or IP address** den vCenter Server ein, zum Beispiel `vcenter01.example.com`. Lassen Sie
   **Port** auf 443.
4. Wählen Sie **Next**. backdafuckup verbindet sich und zeigt das Zertifikat des vCenters.
5. Vergleichen Sie **Certificate SHA-256** mit dem Wert, den Ihr Browser für den vSphere Client zeigt, oder mit der
   Ausgabe dieses Befehls auf der vCenter-Appliance:

   ```bash
   openssl x509 -in /etc/vmware-vpx/ssl/rui.crt -noout -fingerprint -sha256
   ```

6. Wenn beide übereinstimmen, wählen Sie **Trust certificate**.
7. Prüfen Sie den **Display name**; vorgeschlagen wird die Adresse.
8. Geben Sie den SSO-Benutzer mit seiner Domäne ein, zum Beispiel `backup@example.local`, und sein **Password**.
9. Wählen Sie **Connect and add**.

backdafuckup übernimmt die Zertifikate der ESXi-Hosts vom vCenter. Es verwendet sie nur, um den Agenten über die VMware
Tools in Gäste zu kopieren. Klappen Sie das vCenter unter **Sources → Virtualization** auf, um jedes vertrauenswürdige
Zertifikat zu sehen.

**Rescan** und **Remove** funktionieren wie bei einem Pool: siehe [Einen Pool neu scannen](xcp-ng-pools.md#rescan-a-pool)
und [Einen Pool entfernen](xcp-ng-pools.md#remove-a-pool).

## Das Konto ändern {#change-the-account}

Wenn sich das Passwort des vCenter-Benutzers ändert oder das vCenter einen anderen Benutzer verwenden soll:

1. Öffnen Sie **Sources → Virtualization** und klappen Sie das vCenter auf.
2. Wählen Sie **Change account**, geben Sie **User** und **Password** ein und wählen Sie **Sign in and save**.

Der Server meldet sich zuerst mit dem neuen Konto an und behält es nur, wenn er damit dasselbe vCenter erreicht. Jobs,
Restore-Points und die vertrauenswürdigen Zertifikate bleiben.

## Einen Backup-Proxy einrichten {#set-up-a-backup-proxy}

Ein Job liest die Datenträger des Snapshots einer VM über einen Backup-Proxy: backdafuckup hängt jeden Datenträger an die
Proxy-VM an, die ihn dem Server über ihre eigene Verbindung bereitstellt. Vom Datenträger wird nichts auf den Proxy
kopiert.

Bereiten Sie die Proxy-VM vor:
- Linux x64 mit systemd, jede Distribution. 2 vCPUs und 2 bis 4 GB RAM reichen.
- Die erweiterte Einstellung `disk.EnableUUID = TRUE`, damit der Gast die Seriennummern der Datenträger sieht.
- Ein paravirtueller SCSI-Controller mit freien Plätzen für die angehängten Datenträger, am besten ein zweiter (Bus 1)
  neben dem Controller des Systemdatenträgers.
- Sie sieht die Datastores der VMs, die sie bedient: ein Proxy auf jedem Host mit lokalen Datastores, einer pro Cluster
  für gemeinsame Datastores.
- Sie erreicht den Backup-Server auf TCP 9555. Der Proxy baut die Verbindung auf; der Server braucht keinen Weg in den
  Proxy.

Installieren Sie ihn dann:

1. Öffnen Sie **Backup Infrastructure → Backup Proxies** und wählen Sie **Add proxy**.
2. Geben Sie einen **Name** ein, zum Beispiel den Namen der Proxy-VM. Er erscheint in den Job-Logs.
3. Wählen Sie **Create install token**.
4. Lassen Sie **Linux** gewählt und kopieren Sie den Befehl.
5. Führen Sie den Befehl als `root` auf der Proxy-VM aus.
6. Warten Sie, bis der Proxy als online angezeigt wird, und wählen Sie dann **Done**.

Der Befehl enthält ein einmaliges Installations-Token und wird nur einmal angezeigt. Updates, Windows-Proxys und
Repositories auf Proxys beschreibt [Backup-Proxys](proxies.md).

## Wie ein Job seinen Proxy wählt {#how-a-job-chooses-its-proxy}

Standardmäßig wählt ein Job automatisch. Er verwendet einen verbundenen Proxy, dessen VM eingeschaltet ist, einen freien
SCSI-Platz hat und alle Datastores der VM sieht, in dieser Reihenfolge:
1. den Proxy, der das Repository des Jobs hält: Er schreibt das Backup dann selbst, und die Daten gehen nicht über den
   Backup-Server;
2. einen Proxy auf dem Host der VM;
3. einen Proxy im Cluster der VM;
4. den Proxy mit den wenigsten angehängten Datenträgern.

Das Session-Log nennt den Proxy und warum andere nicht verwendet wurden.

Um einen Job an bestimmte Proxys zu binden, wählen Sie sie unter **Backup proxies** im Abschnitt
**Transport and performance** des Jobs. Nur diese Proxys lesen dann seine Datenträger, in derselben Reihenfolge der
Bevorzugung. Kann es keiner von ihnen, schlägt die VM mit dem Grund fehl. Ein Proxy, der unter
**Backup Infrastructure → Backup Proxies** als **only when named** markiert ist, bedient nur die Jobs, die ihn nennen.

## Was ein vSphere-Backup macht {#what-a-vsphere-backup-does}

- Der Job macht einen VM-Snapshot ohne Arbeitsspeicher namens `backdafuckup temporary snapshot` und löscht ihn, nachdem
  die Datenträger gelesen sind. Snapshots, die Sie selbst gemacht haben, werden nie angefasst. Snapshots mit
  Arbeitsspeicher werden für vSphere-VMs nicht angeboten.
- Das erste Backup einer VM schaltet die Änderungsverfolgung ([CBT](glossary.md#cbt)) ein, auch während die VM
  läuft. Das erste Backup liest nur die belegten Bereiche jedes Datenträgers, spätere nur die seit dem vorigen Backup
  geänderten Blöcke. Wenn die Änderungsverfolgung zurückgesetzt wird (zum Beispiel durch ein Storage vMotion bei manchen
  vSphere-Versionen), liest das nächste Backup wieder die belegten Bereiche, mit einer Warnung, die den Grund nennt.
- Unabhängige Datenträger, Raw Device Mappings und Multi-Writer-Datenträger werden mit einer Warnung ausgelassen: vSphere
  macht von ihnen keine Snapshots.
- Datenträger, die ein Job bei einer VM auslässt (siehe [Einstellungen je VM](backup-jobs.md#settings-per-vm)), bleiben
  im Snapshot der VM, weil vSphere alle Datenträger einer VM in den Snapshot nimmt, werden aber weder an den Proxy
  angehängt noch gelesen.
- Mit dem backdafuckup-Agenten in einer Windows-VM funktioniert die Gastverarbeitung wie bei XCP-ng: VSS, SQL Server und
  Active Directory (siehe [Gast-Agenten](guest-agents.md)). Ohne den Agenten stellen die VMware Tools den Snapshot still:
  VSS unter Windows (anwendungskonsistent), eingefrorene Dateisysteme unter Linux (nur dateisystemkonsistent, mit einer
  Warnung). Können die Tools nicht stilllegen, wird der Snapshot ohne Stilllegung erneut gemacht, mit einer Warnung.
- Ein Job installiert einen fehlenden Agenten mit seinen Windows-Zugangsdaten über SMB. Hat die VM keine Adresse, die der
  Server auf Port 445 erreicht, installiert der Job den Agenten über die VMware Tools: Die Dateien gehen über den
  ESXi-Host der VM. Bei eingeschalteter Benutzerkontensteuerung verwenden Sie das integrierte Administratorkonto oder ein
  Domänenkonto in der lokalen Gruppe Administratoren.
- Nach einem Absturz des Backup-Servers entfernt die Bereinigung übrig gebliebene Backup-Snapshots und Datenträger, die
  noch an einem Proxy hängen.

Die Einstellungen eines Jobs beschreibt [Backup-Jobs](backup-jobs.md).

VMs auf VMFS6-Datastores eines HPE Alletra MP lassen sich auch aus Array-Snapshots lesen: siehe
[Backup aus Storage-Snapshots](storage-snapshots.md).

## Restores in das vCenter {#restores-into-the-vcenter}

Restores schreiben die Datenträger ebenfalls über einen Backup-Proxy. Wie Sie wiederherstellen:
[Eine ganze VM wiederherstellen](restore-vm.md), [Instant Recovery](instant-recovery.md) und
[Dateien und Ordner](file-restore.md).
