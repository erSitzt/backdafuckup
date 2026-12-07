---
audience: [everyone]
group: start
order: 30
translated-from: 8c1df9eed78d
---
# Was Ihre Rolle darf

Ihre Rolle steht neben Ihrem Namen in der oberen Leiste. Die Konsole graut aus, was Ihre Rolle nicht erlaubt; zeigen
Sie mit der Maus auf eine ausgegraute Aktion, um zu sehen, welche Rolle sie braucht.

## Die Rollen {#the-roles}

Jede Rolle enthält die Rechte der Rollen über ihr in dieser Tabelle:

| Rolle | Darf |
|---|---|
| **Read-only** | Jobs, Sessions und ihre Logs, Restore-Points, das Inventory, die Infrastruktur, die SQL-Server- und Tape-Kataloge und Instant Recoveries sehen. Keine wiederhergestellten Daten: kein Durchsuchen von Dateien, keine Verzeichnis- oder Kubernetes-Objekte. |
| **Restore operator** | Jede Art von Restore: ganze VMs, Instant Recovery, Dateien, SQL-Server-Datenbanken, Active-Directory-Objekte, Kubernetes-Namespaces, von Tape. Restore-Sessions stoppen. |
| **Operator** | Dinge ausführen: Jobs starten und pausieren, Sessions stoppen, Restore-Points prüfen, Quellen neu scannen, Agenten testen, Tapes bedienen. |
| **Administrator** | Dinge ändern: Jobs, Quellen, Repositories, Zugangsdaten, Proxys, Agenten, Storage-Systeme, Tape-Einrichtung, Einstellungen und Benutzer. Restore-Points löschen. |

Ein Administrator vergibt Rollen unter **Administration → Users & Roles** oder über Gruppen des Active Directory oder
eines Identity Providers. Siehe [Benutzer, Rollen und Anmeldung](users-and-roles.md).

## Read-only {#read-only}

Sehen Sie sich um: [Home und die Statuswand](home.md), [History und Sessions](history.md), [Inventory](inventory.md)
und **Backups & Restore**.

## Restore operator {#restore-operator}

Beginnen Sie mit [Restore](restore.md): Suchen Sie einen Restore-Point und wählen Sie, was Sie daraus wiederherstellen.

## Operator {#operator}

Beginnen Sie mit [Einen Job sofort starten](backup-jobs.md#run-a-job-now) und [History und Sessions](history.md).
Fehlgeschlagene und versäumte Backups stehen auf **Home** unter **Needs attention**.

## Administrator {#administrator}

Beginnen Sie mit [Erste Schritte](getting-started.md).

## Rollen auf Objektgruppen {#roles-on-object-groups}

Eine Rolle kann auch nur für einige VMs, Computer und SQL-Server-Instanzen gelten: die einer Objektgruppe. Zum Beispiel
stellt ein Team die VMs seiner eigenen Anwendung wieder her und sonst nichts. Eine Rolle auf einer Gruppe kommt zu Ihrer
Rolle hinzu: Ein Read-only-Benutzer mit Restore operator auf einer Gruppe sieht alles und stellt die VMs der Gruppe
wieder her. Ohne eigene Rolle sehen Sie nur die VMs der Gruppe, ihre Restore-Points, Jobs und Sessions.

Manches braucht eine eigene Rolle, nicht eine auf einer Gruppe: einen Computer als VM wiederherstellen, Kubernetes,
Restores von Tape und jede Änderung an der Einrichtung.

## SQL publisher {#sql-publisher}

SQL publisher stellen Kopien von SQL-Server-Datenbanken aus Backups auf Testinstanzen bereit, zum Beispiel für
Entwickler. Sie sehen nur den Bereich SQL Server, ihre eigenen Sessions und ihre API-Tokens. Eine Bereitstellung
überschreibt nie eine Datenbank. Beginnen Sie mit [SQL-Server-Datenbanken bereitstellen](sql-publishing.md).
