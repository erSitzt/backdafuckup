---
routes: [/infrastructure/credentials]
manual: credentials
translated-from: 749e67374578
---
# Credentials

Die Konten, die der Backup-Server in VMs und Computern verwendet: um den Agenten zu installieren, Dateien
wiederherzustellen und mit SQL Server zu arbeiten.

## Alle {#everyone}
- Passwörter und Schlüssel werden verschlüsselt gespeichert und nie wieder angezeigt, auch nicht Administratoren.

## Administrator {#administrator}
- **Add credentials** unter **Windows credentials**: ein Administratorkonto für die Installation des Agenten,
  geschrieben `DOMAIN\user`, `user@domain` oder `.\Administrator`.
- **Add credentials** unter **Linux credentials**: `root` oder ein Konto, das sudo verwenden darf, für Datei-Restores in
  Linux-VMs.
- **Add login** unter **SQL Server logins**: ein Login zum Wiederherstellen und Bereitstellen von Datenbanken.
- Nachdem eine Linux-VM neu installiert wurde, löschen Sie ihren alten Schlüssel unter **Known SSH hosts**.
