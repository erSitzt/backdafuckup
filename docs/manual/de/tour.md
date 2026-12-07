---
translated-from: bf740c5c6df5
---
# Tour

Die geführte Tour durch die Konsole. Jeder Abschnitt ist ein Stopp, in dieser Reihenfolge. Der erste und der letzte
Stopp erscheinen in der Mitte des Bildschirms; jeder andere Stopp zeigt auf das Element, dessen `data-tour`-Wert die Id
des Abschnitts ist. Stopps, deren Element die Rolle des Benutzers nicht sieht, werden übersprungen.

## Willkommen {#welcome}

Diese kurze Tour zeigt, wo was in der backdafuckup-Konsole liegt. Benutzen Sie die Pfeiltasten oder die Knöpfe; Esc
beendet sie. Sie können sie jederzeit wieder aus der Hilfe starten.

## Hilfe zu dieser Seite {#help-for-this-page}

Jede Seite hat ihre eigene Hilfe: wofür die Seite da ist und was Ihre Rolle dort tun kann. Öffnen Sie sie hier oder mit
F1; sie durchsucht auch das Handbuch.

## Home {#home}

Was Aufmerksamkeit braucht, was gerade und als Nächstes läuft und wie voll die Repositories sind.

## Backup Jobs {#backup-jobs}

Was gesichert wird, wohin und wann. Starten Sie einen Job sofort, pausieren Sie ihn oder legen Sie einen neuen an.

## History {#history}

Jede Backup-, Restore- und Wartungs-Session mit ihrem Log, die neueste zuerst.

## Backups & Restore {#backups--restore}

Jede gesicherte VM, jeder Computer und jeder Namespace mit seinen Restore-Points. Stellen Sie von hier eine ganze VM,
Dateien, SQL-Server-Datenbanken oder Active-Directory-Objekte wieder her.

## Instant Recovery {#instant-recovery}

VMs, die direkt aus einem Restore-Point laufen, und ihr Umzug auf den Produktionsspeicher.

## SQL Server {#sql-server}

Die Datenbanken der gesicherten SQL-Server-Instanzen: Stellen Sie sie auf einen Zeitpunkt wieder her, stellen Sie Kopien
bereit oder exportieren Sie Backups.

## Virtualization {#virtualization}

Die XCP-ng-Pools und vCenter, deren VMs gesichert werden.

## Kubernetes Clusters {#kubernetes-clusters}

Die Cluster, deren Namespaces gesichert werden.

## Computers {#computers}

Physische Computer, die der backdafuckup-Agent auf ihnen sichert.

## Inventory {#inventory}

Die VMs, Hosts, Speicher und Netzwerke der Pools und vCenter, und ob jede VM ein Backup hat.

## Repositories {#repositories}

Wo die Backups liegen: Verzeichnisse auf dem Server oder auf Proxys, S3-Buckets und Scale-out-Repositories.

## Backup Proxies {#backup-proxies}

Maschinen, die Datenträger nah an den Daten lesen und Backups schreiben.

## Guest Agents {#guest-agents}

Die Agenten in Windows-VMs, die Backups anwendungskonsistent machen.

## Storage Systems {#storage-systems}

Storage-Arrays, aus deren Snapshots Backups lesen können.

## Tape {#tape}

Tape-Libraries und Laufwerke, Kassetten, Media-Pools und Tape-Jobs.

## Administration {#administration}

Benutzer und Rollen, das Audit-Log, Einstellungen, Zugangsdaten und API-Tokens.

## API Tokens {#api-tokens}

Schlüssel für Skripte und andere Systeme, die die API in Ihrem Namen nutzen.

## About {#about}

Die Version des Servers und die Komponenten, aus denen er gebaut ist.

## Help {#help}

Das ganze Handbuch, mit einer Liste der Kapitel für Ihre Rolle.

## Fertig {#ready}

Das ist die Konsole. Wenn Sie auf einer Seite unsicher sind, öffnen Sie ihre Hilfe; sie verlinkt auf den passenden Teil
des Handbuchs.
