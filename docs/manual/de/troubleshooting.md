---
audience: [administrator, operator]
group: reference
order: 50
translated-from: f786bb2cf9f0
---
# Fehlerbehebung

Dieses Kapitel listet häufige Probleme mit ihrer Ursache und was zu tun ist. Es richtet sich an Administratoren und
Operatoren. Viele Lösungen ändern die Einrichtung und brauchen die Rolle Administrator.

## Wo Sie zuerst nachsehen {#where-to-look-first}

1. **Home**, Karte **Needs attention**: fehlgeschlagene und verpasste Backups, Repositories, die volllaufen, Agenten,
   Proxys und Extents, die offline sind, nicht erreichbare Verbindungen und Storage-Systeme. Jeder Eintrag führt zu der
   Seite, auf der Sie handeln können.
2. **Das Log der Session:** Öffnen Sie **History** und die Session. Jedes Problem hat eine Zeile mit seinem Grund, und
   sie nennt die beteiligten Hosts, Adressen und Ports.
3. **Das Server-Log**, für Probleme außerhalb einer Session: `sudo journalctl -u backdafuckup` oder die Dateien in
   `/var/log/backdafuckup` unter Linux, die Dateien in `%ProgramData%\backdafuckup\logs` unter Windows. Es wird 30 Tage
   aufbewahrt.
4. **Administration → Audit Log**, um zu sehen, wer etwas geändert oder gestartet hat (Rolle Administrator).

## Der Server und die Konsole {#the-server-and-the-console}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| Der Dienst startet nicht; sein Log sagt, dass die Katalogdatenbank noch nicht erreichbar ist. | PostgreSQL läuft nicht, oder der Server erreicht es nicht. Der Server wartet bis zu 3 Minuten darauf. | Starten Sie PostgreSQL und prüfen Sie Host und Port im Connection-String (siehe [Katalogdatenbank](configuration.md#catalog-database)). |
| Der Dienst hält sofort mit einem Datenbankfehler an. | Ein falsches Passwort oder ein falscher Datenbankname im Connection-String. | Korrigieren Sie den Connection-String und starten Sie den Dienst neu. |
| Linux: Der Dienst startet nicht, und systemd meldet einen Namespace-Fehler. | Ein Pfad in `ReadWritePaths` der Service-Unit existiert nicht. | Legen Sie das Verzeichnis an, entfernen Sie es aus der Unit oder schreiben Sie ein `-` davor (`-/mnt/backup`); dann `sudo systemctl daemon-reload` und starten Sie den Dienst. |
| Die Konsole fragt nach einem Setup-Token. | Es gibt noch keinen Benutzer. | Lesen Sie das Token aus dem Server-Log oder aus der Datei `setup-token` im Datenverzeichnis (siehe [Erste Anmeldung](installation.md#first-sign-in)). |
| Der Browser warnt vor dem Zertifikat des Servers. | Der Server verwendet sein eigenes selbstsigniertes Zertifikat. | Prüfen Sie die Adresse und akzeptieren Sie es, oder geben Sie dem Server ein Zertifikat Ihrer Zertifizierungsstelle (siehe die [Konfigurationsreferenz](configuration.md#web-server-port-and-certificate)). |
| Eine Aktion ist ausgegraut. | Ihre Rolle erlaubt sie nicht. | Fahren Sie mit der Maus darüber: Der Tooltip nennt die Rolle, die sie braucht. Fragen Sie einen Administrator. |
| Eine Seite oder ein API-Aufruf antwortet "Your role … does not allow …; it needs …". | Ihre Rolle oder Ihre Rolle auf einer Objektgruppe reicht nicht so weit. | Bitten Sie einen Administrator um die Rolle oder um eine Rolle auf einer Gruppe, die jedes beteiligte Objekt enthält. |

## Anmeldung und API-Tokens {#sign-in-and-api-tokens}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| "Invalid user name or password." | Ein falscher Name oder ein falsches Passwort. | Prüfen Sie beides. Ein Administrator kann für einen lokalen Benutzer **Set a new password** wählen. |
| "Too many failed attempts. Try again in 15 minutes." | Ein lokaler Benutzer hat fünfmal ein falsches Passwort eingegeben. | Warten Sie 15 Minuten, oder bitten Sie einen Administrator, den Benutzer mit **Unlock** zu entsperren oder **Set a new password** zu wählen. |
| "Too many failed sign-ins for … Try again in … minutes." | Mehr als zehn fehlgeschlagene Anmeldungen für diesen Benutzernamen innerhalb von 15 Minuten. | Warten Sie die angezeigte Zeit ab. |
| Ein Benutzer ist unter **Users & Roles** als **locked** markiert. | Ein Administrator hat ihn gesperrt, oder er ist nach fehlgeschlagenen Anmeldungen gesperrt. | **Unlock** im Menü des Benutzers (**⋮**). |
| Active Directory: "… is not in any backdafuckup group of the directory." | Das Konto ist in keiner der Gruppen, die für die Rollen festgelegt sind. | Nehmen Sie das Konto in eine Gruppe auf, oder geben Sie seiner Gruppe eine Rolle auf einer Objektgruppe (siehe [Anmeldung über Active Directory](users-and-roles.md#sign-in-through-active-directory)). |
| Active Directory: Die Anmeldung nennt jeden Domain Controller mit einem Fehler. | Kein Domain Controller hat geantwortet, oder der Server vertraut einem Zertifikat nicht. | Prüfen Sie die Namen unter **Domain controllers**, die Ports 636 oder 389 und die Zertifikate mit **Test** (siehe [Die Zertifikate der Domain Controller](users-and-roles.md#the-domain-controllers-certificates)). |
| Identity Provider: Die Anmeldeseite sagt, dass der Benutzer keinen der Rollenwerte hat. | Das Token des Providers enthält keinen Wert, der für eine Rolle festgelegt ist. | Weisen Sie dem Benutzer beim Provider eine App-Rolle oder Gruppe zu (siehe [Anmeldung über einen Identity Provider](users-and-roles.md#sign-in-through-an-identity-provider)). |
| Entra ID bricht die Anmeldung mit AADSTS50105 ab. | *Assignment required* ist an, und der Benutzer ist der Anwendung nicht zugewiesen. | Weisen Sie den Benutzer oder seine Gruppe einer App-Rolle zu. |
| Entra ID: Die Anmeldung sagt, dass der Groups-Claim fehlt. | Entra ID lässt den Claim `groups` bei Benutzern in mehr als 200 Gruppen weg. | Verwenden Sie App-Rollen und den Rollen-Claim `roles`. |
| Ein Verzeichnisbenutzer kann kein API-Token anlegen. | Verzeichnisbenutzer bekommen Tokens nur, wenn ein Lookup-Konto sie erneut prüft. | Ein Administrator wählt ein **Lookup account** unter **Administration → Settings**, Reiter **Active Directory sign-in**. |
| Ein Skript bekommt 401 Unauthorized. | Das Token ist gelöscht oder abgelaufen, sein Benutzer ist gesperrt, oder sein Benutzer aus dem Verzeichnis oder vom Provider hat sich 30 Tage nicht angemeldet. | Siehe [API und API-Tokens](api.md). |

## XCP-ng- und XenServer-Backups {#xcp-ng-and-xenserver-backups}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| Das Session-Log warnt, dass ein Datenträger mit dem HTTP-Export statt über NBD gelesen wurde. | Kein Pool-Netzwerk mit dem Zweck NBD, das der Backup-Server erreicht. Der HTTP-Export liest jedes Mal den ganzen belegten Datenträger. | Schalten Sie NBD auf einem Pool-Netzwerk ein und lassen Sie den Server es auf TCP 10809 erreichen (siehe [XCP-ng- und XenServer-Pools](xcp-ng-pools.md)). |
| Eine VM schlägt in einem Job mit dem **Disk transport** **NBD only** fehl. | NBD lässt sich für ihre Datenträger nicht nutzen. | Machen Sie NBD erreichbar, oder wählen Sie im Job **Automatic (NBD, otherwise HTTP export)**. |
| NBD-Verbindungen laufen in einen Timeout ("no answer to the TCP connection"). | Eine Firewall verwirft TCP 10809, oder die Antworten der Hosts kommen nie zurück. | Prüfen Sie die Firewalls zwischen dem Server und den Hosts und die der Hosts selbst. Die Schnittstellen der Hosts im NBD-Netzwerk brauchen eine Route zurück zum Server: ein Gateway oder eine Server-Adresse im selben Subnetz. |
| NBD-Verbindungen schlagen mit "Connection refused" fehl. | Kein Netzwerk hat den Zweck NBD, oder der NBD-Dienst der Hosts lauscht nicht. | Führen Sie die Befehle unten auf einem Host aus. |
| Ein Backup liest die ganzen Datenträger einer VM erneut, mit einer Warnung zu Changed Block Tracking. | Die VM wurde migriert (auch innerhalb des Pools, zum Beispiel bei einem Rolling Pool Update), ihr Host ist abgestürzt oder wurde neu gestartet, ihr Datenträger wurde auf anderen Speicher verschoben, oder das Tracking wurde aus- und wieder eingeschaltet. Die Warnung nennt die gefundenen Migrationen und Neustarts. | Nichts: Die nächsten Backups sind wieder inkrementell. Planen Sie nach jedem Host-Update ein vollständiges Lesen der migrierten VMs ein. |
| Eine VM schlägt vor ihrem Snapshot fehl, weil ein Speicher zu wenig freien Platz hat. | Ein Snapshot braucht Platz, bis er freigegeben wird. Jeder Speicher der VM muss standardmäßig 5 % frei haben. | Schaffen Sie Platz auf diesem Speicher. Die Grenze steht in der [Konfigurationsreferenz](configuration.md#xcp-ng-and-xenserver). |
| Ein Host lehnt den HTTP-Export oder einen Upload beim Restore ab. | Der Host nimmt das VHD-Format nicht an. | Stellen Sie dieses Format in der [Konfigurationsreferenz](configuration.md#xcp-ng-and-xenserver) auf raw um. |
| Das Session-Log sagt, es habe auf den Snapshot einer anderen VM auf demselben Speicher gewartet. | VMs auf einem Speicher bekommen ihre Snapshots nacheinander, damit ein eingefrorener Gast nicht wartet. | Nichts; das Lesen der Datenträger läuft trotzdem parallel. |

Um auf einem Host zu sehen, welches Netzwerk den Zweck NBD hat, welche Adresse jeder Host darin hat und ob der NBD-Dienst
lauscht:

```bash
xe network-list params=uuid,name-label,purpose
xe pif-list params=host-name-label,network-name-label,IP
systemctl status xapi-nbd
ss -ltnp | grep 10809
```

## Gastverarbeitung und Agenten {#guest-processing-and-agents}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| Das Backup ist absturzkonsistent, mit einer Warnung: Der Gast konnte nicht eingefroren werden. | Windows hält die Schreibvorgänge des Gasts höchstens 10 Sekunden an, und der Snapshot der VM hat länger gedauert. Jeder Datenträger verlängert den Snapshot. | Nehmen Sie weniger Datenträger in den Snapshot: Ergänzen Sie `[NOBAK]` im Namen von Datenträgern ohne Backup-Wert. Für SQL Server 2022 und neuer wählen Sie als **Method** **SQL Server snapshot where SQL Server 2022+ runs, VSS for all other VMs**. Um stattdessen die VM fehlschlagen zu lassen, wählen Sie **Fail the VM** unter **If the guest cannot be frozen**. |
| Ein Restore-Point sagt, dass seine Datenträger nacheinander erfasst wurden. | Eine VM mit mehreren Datenträgern wurde gesichert, ohne dass der Gast seine Schreibvorgänge anhielt. | Schalten Sie **Guest processing** mit dem Agenten für VMs ein, deren Daten sich über mehrere Datenträger erstrecken. |
| Ein Agent ist unter **Backup Infrastructure → Guest Agents** offline. | Sein Dienst läuft nicht, der Gast erreicht den Server nicht auf TCP 9555, oder die Server-Adresse ist falsch. | Prüfen Sie den Dienst `BackdafuckupAgent` im Gast, den Weg nach außen zu TCP 9555 und die **Address under which the guests reach this server** unter **Settings** auf dieser Seite. |
| Die Push-Installation kann sich nicht verbinden. | TCP 445 ist gesperrt, oder die VM meldet keine Adresse (keine Gast-Tools). | Erlauben Sie TCP 445 vom Server, installieren Sie die Gast-Tools oder installieren Sie mit **Download setup**. |
| Die Push-Installation wird mit einem lokalen Konto abgelehnt. | Windows filtert Netzwerkanmeldungen lokaler Administratoren. | Verwenden Sie ein Domänenkonto in der lokalen Gruppe Administratoren oder den eingebauten Administrator (siehe [Konten und Berechtigungen](permissions.md#windows-accounts-for-the-guest-agent)). |
| Ein Endpoint-Schutz blockiert oder meldet die Push-Installation. | Eine Datei auf eine Admin-Freigabe zu kopieren und aus der Ferne einen Dienst anzulegen, sieht wie ein Angriff aus. | Erlauben Sie es in Ihrem Endpoint-Schutz (siehe [Gast-Agenten](guest-agents.md)), oder verwenden Sie das Setup-Paket. |
| Die Session warnt, dass eine SQL-Server-Datenbank nicht angehalten werden konnte. | Die Datenbank ist offline, oder dem Konto fehlen Rechte. | Verwenden Sie ein Konto, das auf der Instanz `sysadmin` ist (siehe [SQL-Server-Konten](permissions.md#sql-server-accounts)). |
| Die Log-Kette einer Datenbank ist *broken*. | Ein anderes Werkzeug hat ein Log-Backup gemacht, die Datenbank wurde durch einen Restore überschrieben, oder ein Log-Backup fehlt im Repository. | Lassen Sie genau ein Werkzeug Log-Backups machen: Schalten Sie die Log-Backups von Wartungsplänen und anderen Produkten aus. Der nächste Lauf beginnt eine neue Kette mit einem Vollbackup. |
| Die Aufgabe eines Computers endet mit der Warnung "offline". | Der Computer war beim geplanten Lauf aus. | Nichts: Der Job holt ihn nach, sobald sein Agent wieder online ist. |

## VMware vSphere {#vmware-vsphere}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| Das Hinzufügen eines Hosts wird abgelehnt. | Es ist ein einzelner ESXi-Host. | Fügen Sie sein vCenter hinzu. |
| Eine VM schlägt fehl, weil kein Backup-Proxy ihre Datenträger lesen kann. | Kein verbundener Proxy ist eingeschaltet, hat einen freien SCSI-Platz und sieht alle Datastores der VM. Das Session-Log sagt, warum jeder Proxy nicht genutzt wurde. | Fügen Sie einen Proxy auf dem Host der VM oder in ihrem Cluster hinzu, oder geben Sie dem Proxy einen freien Platz an seinem SCSI-Controller (siehe [Backup-Proxys](proxies.md)). |
| Ein Datenträger wird mit einer Warnung ausgelassen. | Von unabhängigen Datenträgern, Raw Device Mappings und Multi-Writer-Datenträgern lassen sich keine Snapshots machen. | Nichts; sichern Sie ihre Daten auf andere Weise. |
| Ein Backup liest die belegten Bereiche erneut, mit einer Warnung, die den Grund nennt. | Changed Block Tracking wurde zurückgesetzt, zum Beispiel durch ein schnelles Zurückrollen oder ein Storage vMotion. | Nichts: Die nächsten Backups sind wieder inkrementell. |
| Eine Warnung, dass VMware Tools den Snapshot nicht stilllegen (quiesce) konnten. | Die Tools sind im Gast fehlgeschlagen. Der Snapshot wurde erneut ohne Stilllegen gemacht. | Prüfen Sie VMware Tools im Gast, oder installieren Sie den backdafuckup-Agenten. |
| Eine wiederhergestellte Linux-VM findet einen Datenträger nicht, der über `/dev/disk/by-id/…` benannt ist. | Wiederhergestellte Datenträger bekommen neue UUIDs. | Benennen Sie Datenträger in `/etc/fstab` über die UUID ihres Dateisystems. |
| Die Netzwerkkarten einer wiederhergestellten Kopie sind getrennt. | Das Original läuft vielleicht noch mit denselben Adressen. | Verbinden Sie sie im vCenter, sobald das geklärt ist. |

## Restores {#restores}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| Der Dateibrowser listet ein Volume als nicht lesbar. | Es ist BitLocker, LUKS, ReFS, Btrfs, Speicherplätze (Storage Spaces), ein dynamischer Datenträger oder ein Striped- oder Thin-LVM-Volume. | Stellen Sie die ganze VM wieder her oder starten Sie eine Instant Recovery, und kopieren Sie die Dateien von dort. |
| Die neuesten Dateien fehlen im Dateibrowser. | Der Restore-Point ist absturzkonsistent; das Journal des Dateisystems wird nicht nachgespielt. | Verwenden Sie einen anwendungskonsistenten Restore-Point oder einen anderen. |
| Ein ZIP-Download wird als zu groß abgelehnt. | Ein ZIP enthält höchstens eine Million Dateien und Ordner. | Stellen Sie die Auswahl auf eine Netzwerkfreigabe wieder her. |
| Das ZIP enthält eine Datei `_backdafuckup-skipped.txt`. | Links, Spezialdateien und Dateien, deren Inhalt sich nicht korrekt lesen lässt, werden ausgelassen. | Lesen Sie die Datei: Sie nennt jedes Element und den Grund. |
| Ein Restore auf einen DFS-Pfad schlägt auf einem Linux-Server fehl. | Kurze NetBIOS-Namen wie `\\corp\dfs` lassen sich dort nicht auflösen. | Verwenden Sie den vollen DNS-Namen: `\\corp.example\dfs\…`. |
| Ein Restore auf eine Freigabe hört vorzeitig auf. | Die Verbindung ist abgebrochen, oder 100 Fehler hintereinander, zum Beispiel bei einer vollen Freigabe. | Prüfen Sie den Platz auf der Freigabe und die Rechte des Kontos, dann stellen Sie erneut wieder her. |
| **Back into the VM** schlägt sofort fehl. | Der Agent in der VM ist offline oder älter als die Version, die Dateien wiederherstellt. | Warten Sie, bis der Agent online ist; er aktualisiert sich nach einem Server-Update selbst. |
| Einzelne Dateien schlagen bei einem Restore in eine Windows-VM fehl. | Sie sind in der VM in Benutzung. | Schließen Sie das Programm, das sie hält, und stellen Sie sie erneut wieder her. |
| Ein Restore in eine Linux-VM schlägt fehl und zeigt zwei Fingerabdrücke. | Der SSH-Host-Key der VM hat sich geändert, zum Beispiel nach einer Neuinstallation. | Entfernen Sie den alten Schlüssel unter **Administration → Credentials**, **Known SSH hosts**. |
| Ein Restore in eine Linux-VM sagt, dass die Dateien nicht passen. | Die Dateien werden zuerst in `/var/tmp` der VM zwischengespeichert. | Schaffen Sie dort Platz. |
| Ein Restore an den ursprünglichen Ort hält vor dem Schreiben an. | Eine andere laufende VM hat denselben Namen. | Stellen Sie an einem anderen Ort wieder her, oder fahren Sie diese VM vorher herunter oder benennen Sie sie um. |
| Ein wiederhergestellter Domain Controller warnt wegen seiner VM-Generation-ID. | Die VM hat keine Generation-ID, oder sie hat sich nicht geändert. | Starten Sie ihn ohne Netzwerk und behandeln Sie ihn von Hand. Legen Sie Domain Controller aus Vorlagen mit einer VM-Generation-ID an. |
| Das Öffnen eines Verzeichnis-Backups schlägt auf einem Domain Controller fehl. | Sein Windows ist älter als das des Backups, oder ihm fehlt freier Platz für die Kopie. | Wählen Sie einen Domain Controller mit demselben oder einem neueren Windows und Platz für die Datenbank plus 10 %, mindestens 1 GiB mehr. |
| Ein SQL-Server-Restore als neue Datenbank hält an: Eine Datei existiert. | Vorhandene Dateien werden nie ersetzt. | Wählen Sie andere Ordner oder einen anderen Namen. |
| Eine wiederhergestellte oder bereitgestellte Datenbank lässt sich von ihrem Konto nicht öffnen. | Das Konto hat nur `dbcreator`. | Ein `sysadmin` gibt ihm die Datenbank; das Session-Log nennt den Befehl. |
| Das Überschreiben einer Datenbank wird abgelehnt. | Sie hat nicht mehr genau die Dateien des Backups. | Stellen Sie sie stattdessen als neue Datenbank wieder her. |
| Ein als VM wiederhergestellter Computer bleibt im Bootmenü der Firmware stehen; das Sitzungsprotokoll warnt vor seiner EFI-Systempartition. | Der Wiederherstellungspunkt stammt von einem Agenten vor dem 15.12.2026, der Teile von FAT-Volumes wie der EFI-Systempartition als Nullen gespeichert hat. | Sichern Sie den Computer erneut und stellen Sie den neuen Wiederherstellungspunkt wieder her. Um die wiederhergestellte VM zu reparieren, starten Sie sie vom Windows-Installationsmedium, drücken Shift+F10 und führen `mountvol S: /s` und dann `bcdboot C:\Windows /s S: /f UEFI` aus (mit dem Laufwerksbuchstaben, den Windows dort hat). |

## Instant Recovery {#instant-recovery}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| Instant Recovery wird abgelehnt, weil der NFS-Server aus ist. | Er ist aus, bis er in der Konfiguration eingeschaltet wird. | Schalten Sie ihn ein (siehe die [Konfigurationsreferenz](configuration.md#instant-recovery-and-its-nfs-server)). |
| Die Session schlägt fehl: Ein Host "has not reached this server on any of 111/tcp (portmapper), 20048/tcp (MOUNT), 2049/tcp (NFS)". | Eine Firewall zwischen dem Host und dem Server, oder der Host verwendet eine andere seiner Adressen. | Lassen Sie die Adressen des Hosts zu den Ports in [Instant Recovery](requirements.md#instant-recovery) durch. Unter Windows legt das Installationsskript die Regeln an (siehe [Unter Windows installieren](installation.md#install-on-windows)). |
| Das Server-Log sagt, dass Port 111 von rpcbind belegt ist. | rpcbind hält unter Linux den Portmapper-Port. | Lassen Sie den Portmapper-Modus auf automatisch, oder registrieren Sie sich bei rpcbind (siehe die [Konfigurationsreferenz](configuration.md#instant-recovery-and-its-nfs-server)). |
| Das Server-Log sagt, dass Port 2049 belegt ist. | Der NFS-Server des Kernels (Linux) oder die Rolle *Server for NFS* (Windows) hält ihn. | Beenden und deaktivieren Sie den NFS-Server, oder entfernen Sie die Rolle. |
| Ein Host lässt sich nicht wählen. | Er ist getrennt, im Wartungsmodus oder an seiner Grenze für NFS-Datastores. | Wählen Sie einen anderen Host. |
| Der Start lehnt das **Limit for what the VM writes (GiB)** ab. | Der Host legt dort die Auslagerungsdateien der VMs ab; das Limit muss Platz für ihren Arbeitsspeicher plus 1 GiB lassen. | Heben Sie das Limit auf das genannte Minimum an, oder lassen Sie es leer. |
| ESXi pausiert die VM und fragt "There is no more space for virtual disk …". | Das Schreiblimit ist erreicht, oder das Volume des Overlays ist voll. | Beenden Sie die Instant Recovery mit **Stop** (was die VM geschrieben hat, geht verloren) und starten Sie neu mit einem höheren Limit oder ohne. |
| Eine Instant Recovery warnt, dass sie länger als 24 Stunden läuft. | Sie ist dafür gedacht, bald migriert oder beendet zu werden. | Migrieren Sie sie mit **Migrate** auf den Produktionsspeicher, oder beenden Sie sie mit **Stop**. |

Siehe [Instant Recovery](instant-recovery.md).

## Speicherplatz {#disk-space}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| **Needs attention** zeigt ein Repository mit weniger als 15 % frei oder weniger als 14 verbleibenden Tagen. | Das Repository wächst schneller als sein Platz. | Fügen Sie Platz hinzu, behalten Sie weniger Restore-Points oder fügen Sie einen Extent hinzu (siehe [Repositories](repositories.md) und [Scale-out-Repositories](scale-out.md)). |
| Eine VM schlägt vor ihrem Snapshot fehl und nennt den freien Platz eines Speichers. | Ein Speicher der VM hat weniger freien Platz als die Grenze. | Schaffen Sie Platz auf dem Speicher (siehe [XCP-ng- und XenServer-Backups](#xcp-ng-and-xenserver-backups)). |
| Das Backup eines Domain Controllers warnt, dass es ohne die Verzeichniskopie weitergelaufen ist. | Seinem Systemvolume fehlt Platz für eine weitere Kopie der Verzeichnisdatenbank plus 1 GiB. | Schaffen Sie Platz auf dem Systemvolume des Domain Controllers. |
| Die VMs einer Instant Recovery bekommen "no space"-Fehler. | Das Volume des Overlays auf dem Backup-Server ist bis auf seine Reserve voll. | Beenden oder migrieren Sie Instant Recoveries; legen Sie das Overlay auf ein größeres Volume (siehe die [Konfigurationsreferenz](configuration.md#instant-recovery-and-its-nfs-server)). |
| Das Überschreiben einer SQL-Server-Datenbank schlägt aus Platzmangel fehl. | Die wiederhergestellten Dateien brauchen den Platz der Datenbank noch einmal, bis die vorherigen gelöscht sind. | Schaffen Sie so viel Platz auf den Volumes der Datenbank. |

## Kubernetes {#kubernetes}

| Symptom | Ursache | Was zu tun ist |
|---|---|---|
| `TooManyRequests` … "storage is (re)initializing" | Der API-Server startet seinen Watch-Cache neu. | Zunächst nichts: Der Server versucht es bis zu 5 Mal erneut. Wenn es anhält, prüfen Sie die API-Server. |
| "403 Forbidden: the ServiceAccount lacks a permission (apply the current setup manifest)" | Der Cluster hat ein älteres Manifest oder eines ohne die Restore-Rolle. | Wenden Sie das aktuelle Setup-Manifest aus der Konsole an. |
| "The mover pod … cannot start (ImagePullBackOff)" | Das Mover-Image ist nicht in der Registry, oder die Nodes dürfen es nicht laden. | **Mover image**, **Save and push**; prüfen Sie den Modus des Pull-Secrets. |
| "The mover for … did not connect to https://…:9555/… within … minutes" | Der Pod wurde nicht eingeplant, sein Volume wurde nicht angehängt, oder er erreicht den Server nicht. | Prüfen Sie die Adresse unter **Backup Infrastructure → Guest Agents**, **Settings**, und die Firewall vom Pod-Netzwerk zu TCP 9555; sehen Sie sich die Events des Pods an. |
| "The certificate of the backup server … is not trusted" (im Log des Movers) | Der Server verwendet ein Zertifikat Ihrer eigenen Zertifizierungsstelle, die das Mover-Image nicht enthält. | Setzen Sie die Pins des Servers (siehe [Gast-Agenten und Pins](configuration.md#guest-agents-and-pins)). |
| "The snapshot … was not ready to use after 10 minutes" | Der CSI-Snapshotter kann den Snapshot nicht anlegen (Grenze erreicht, Speicher, Klasse). | Prüfen Sie die Events des VolumeSnapshots und das Log von `csi-snapshotter`. Unter vSphere prüfen Sie die Zahl der Snapshots des Volumes. |
| "The namespace … enforces the Pod Security level "restricted"" | Ein Datei-Restore in einen PVC eines solchen Namespaces. | Laden Sie die Dateien als ZIP herunter, oder erlauben Sie für den Namespace während des Restores "baseline". |
| "The PVC … is ReadWriteOncePod and used by …" | Kein zweiter Pod darf den PVC einhängen. | Skalieren Sie den Workload für den Restore auf 0, oder laden Sie die Dateien herunter. |
| "PVC …: the StorageClass … does not exist in cluster … (it has …)" | Dem Zielcluster fehlt die Klasse eines gesicherten PVCs. | Ordnen Sie die Klasse einer zu, die das Ziel hat; die Vorschau zeigt sie. |
| "… restored, but owners are not kept: the volume does not let the mover give files to other users" | Das Ziel-Volume liegt auf einem NFS-Export mit `root_squash` oder Ähnlichem. | Erlauben Sie root auf dem Export für den Restore, oder korrigieren Sie die Besitzer danach; die Dateien sind da. |
| "The account may not escalate ClusterRoles in cluster …" | Dem Setup-Manifest des Clusters fehlt das Recht, Rollen wiederherzustellen. | Wenden Sie das aktuelle Setup-Manifest mit der Restore-Rolle an. |
| "PVC …: objects only, not its data – no VolumeSnapshotClass for the CSI driver …" | Der Treiber hat keine Snapshot-Klasse, und kein Node-Agent liest das Volume. | Fügen Sie eine VolumeSnapshotClass für den Treiber hinzu, oder installieren Sie den Node-Agenten; er liest das Volume, solange ein laufender Pod es eingehängt hat. |
| "Pod volumes asked for, not backed up: … needs the node agent" | Die Annotation eines Pods oder der Job verlangt Pod-Volumes, und der Cluster hat keinen Node-Agenten (oder keinen auf diesem Node). | Installieren Sie den Node-Agenten, oder entfernen Sie die Annotation oder den Schalter des Jobs. |
| "The node agent backdafuckup-node/… on node … cannot be reached by exec: … 403" | Dem Setup-Manifest fehlt die Berechtigung des Node-Agenten. | Wenden Sie das aktuelle Setup-Manifest an. |
| "… does not exist (the pod runs elsewhere, or was replaced)" (Node-Agent) | Der Pod ist zwischen der Planung und dem Lesen umgezogen oder neu gestartet. | Führen Sie das Backup erneut aus. |
| Das Log des Node-Agenten sagt, dass der Ordner seines eigenen Pods fehlt. | Das Kubelet-Verzeichnis der Plattform des Clusters ist nicht dort, wo das Kubelet seine Pods ablegt. | Prüfen Sie die Plattform des Clusters auf seinem Reiter **Platform**; setzen Sie sie mit **Set platforms** von Hand, wenn sie nicht erkannt wird. |
| "The kubelet … cannot be reached, or its certificate is neither signed by the cluster CA for … nor its own …" | Das Zertifikat des Kubelets stammt von einer anderen Zertifizierungsstelle. | Für Backups nichts: Das Lesen funktioniert weiter, nur die Nutzungszahlen des Kubelets fehlen. Nehmen Sie sie stattdessen aus Prometheus. |
| "Usage numbers of …: …" (Warnung) | Die Prometheus-Abfrage oder die Statistiken des Node-Agenten sind fehlgeschlagen. | **Usage numbers**, **Test** nennt das Ergebnis jeder Abfrage; prüfen Sie Adresse, Anmeldung, Zertifikat und Label-Filter. |
| "The agent of cluster … is not connected to this server" | Der Pod des Cluster-Agenten läuft nicht oder erreicht den Server nicht. | Führen Sie `kubectl -n backdafuckup-system logs deploy/backdafuckup-agent` aus: Es nennt die Server-Adresse und den Fehler. |
| "Cannot connect to the backup server … 401" (im Log des Cluster-Agenten) | Das Verbindungs-Token ist nicht das aktuelle des Clusters: Der Cluster wurde erneut hinzugefügt oder umgestellt. | Wenden Sie das aktuelle **Setup manifest with the agent** an. |
| "the agent cannot reach the API server …" (Server-Log) | Der Cluster-Agent kann keine Verbindung zum API-Server im Cluster öffnen. | Prüfen Sie die Network Policies in `backdafuckup-system`. |

Siehe [Kubernetes-Cluster](kubernetes.md) und [Kubernetes-Namespaces wiederherstellen](kubernetes-restore.md).

## Ein Problem melden {#report-a-problem}

Wenn Sie um Hilfe bitten oder einen Fehler melden, geben Sie an:

- die Version aus **About** (auch in der oberen Leiste angezeigt);
- das Log der Session von ihrer Seite unter **History**, mit der Zeit des Problems;
- die Zeilen des Server-Logs um diese Zeit;
- was Sie getan haben und was Sie erwartet haben.

Entfernen Sie Passwörter, Schlüssel und interne Namen, bevor Sie Logs außerhalb Ihrer Organisation weitergeben.
