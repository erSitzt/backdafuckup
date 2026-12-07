---
audience: [administrator]
group: back-up
order: 19
translated-from: b181c42c9775
---
# Zugangsdaten

backdafuckup verwaltet die Konten, die es in VMs und auf Computern verwendet, unter **Administration → Credentials**:
Windows-Konten, Linux-Konten und SQL-Server-Logins. Zum Hinzufügen und Löschen brauchen Sie die Rolle Administrator.

Passwörter und Schlüssel werden verschlüsselt gespeichert und nie wieder angezeigt, auch Administratoren nicht. Jobs
und Restores verweisen auf Zugangsdaten, indem man sie aus einer Liste wählt; wer einen Restore startet, sieht das
Passwort also nie.

> [!TIP]
> Zugangsdaten lassen sich nicht ändern. Wenn sich ein Passwort ändert, fügen Sie das Konto neu hinzu, wählen Sie den
> neuen Eintrag in den Jobs, die es verwenden, und löschen Sie danach den alten Eintrag.

## Windows-Zugangsdaten {#windows-credentials}

Windows-Konten werden verwendet:
- um den Agenten über SMB (Port 445) zu installieren: **Install agent** unter
  **Backup Infrastructure → Guest Agents**, **Install** unter **Sources → Computers** und
  **Install the agent where it is missing, with** in einem Backup-Job;
- um Dateien auf eine Netzwerkfreigabe wiederherzustellen (siehe [Dateien und Ordner](file-restore.md));
- als SQL-Server-Konto: Der Agent meldet sich mit dem Konto in der VM an (siehe [SQL-Server-Logins](#sql-server-logins)).

Für die Installation des Agenten muss das Konto auf den Zielrechnern Administrator sein:
- Ein Domänenkonto in der lokalen Gruppe Administratoren funktioniert direkt: `DOMAIN\user` oder `user@domain`.
- Von den lokalen Konten funktioniert nur das integrierte `.\Administrator` ohne Änderungen. Windows schränkt
  Netzwerkanmeldungen anderer lokaler Administratoren ein (Benutzerkontensteuerung). Siehe
  [Konten für die Push-Installation](guest-agents.md#accounts-for-the-push-installation).

So fügen Sie ein Windows-Konto hinzu:

1. Öffnen Sie **Administration → Credentials**.
2. Wählen Sie unter **Windows credentials** **Add credentials**.
3. Geben Sie **User name** und **Password** ein.
4. Geben Sie optional eine **Description** ein, zum Beispiel wofür das Konto da ist.
5. Wählen Sie **Save**.

## Linux-Zugangsdaten {#linux-credentials}

Linux-Konten werden verwendet, um Dateien über SSH (Port 22) in Linux-VMs wiederherzustellen. Verwenden Sie `root` oder
ein Konto, das `sudo` verwenden darf.

1. Öffnen Sie **Administration → Credentials**.
2. Wählen Sie unter **Linux credentials** **Add credentials**.
3. Geben Sie den **User name** ein.
4. Geben Sie das **Password** ein, oder fügen Sie einen **Private key** im OpenSSH- oder PEM-Format ein. Hat der
   Schlüssel eine Passphrase, geben Sie sie unter **Key passphrase** ein.
5. Wenn `sudo` nach einem Passwort fragt, geben Sie es unter **sudo password** ein. Meist ist es dasselbe wie das
   Anmeldepasswort.
6. Geben Sie optional eine **Description** ein.
7. Wählen Sie **Save**.

Die Liste zeigt für jedes Konto, ob es sich mit Passwort oder privatem Schlüssel anmeldet und ob es ein sudo-Passwort
hat.

## SQL-Server-Logins {#sql-server-logins}

SQL-Server-Logins werden verwendet, um Datenbanken wiederherzustellen und bereitzustellen, und von Jobs, die SQL Server
sichern. Der Agent in der VM verbindet sich damit lokal. Ein Windows-Konto aus
[Windows-Zugangsdaten](#windows-credentials) funktioniert ebenso.

Was das Login braucht:
- um eine Datenbank wiederherzustellen oder bereitzustellen: `dbcreator`; um eine vorhandene Datenbank zu ersetzen:
  `sysadmin`;
- als **SQL Server account** eines Backup-Jobs (SQL-Server-Snapshot oder Log-Backups): `sysadmin` auf den
  SQL-Server-Instanzen.

So fügen Sie ein Login hinzu:

1. Öffnen Sie **Administration → Credentials**.
2. Wählen Sie unter **SQL Server logins** **Add login**.
3. Geben Sie **Login name** und **Password** ein.
4. Geben Sie optional eine **Description** ein.
5. Wählen Sie **Save**.

## Bekannte SSH-Hosts {#known-ssh-hosts}

Die erste SSH-Verbindung zu einer Linux-VM vertraut dem Host-Schlüssel der VM. Spätere Verbindungen müssen denselben
Schlüssel vorweisen; eine VM mit einem anderen Schlüssel wird abgewiesen. **Known SSH hosts** listet jeden
vertrauenswürdigen Schlüssel mit der Zeit und dem Benutzer, der ihm vertraut hat.

Nachdem Sie eine VM neu installiert haben, entfernen Sie ihren alten Schlüssel: Wählen Sie den Lösch-Knopf in ihrer
Zeile und bestätigen Sie mit **Forget**. Die nächste Verbindung vertraut jedem Schlüssel, den die VM vorweist.

## Zugangsdaten löschen {#delete-a-credential}

Wählen Sie den Lösch-Knopf in der Zeile der Zugangsdaten und bestätigen Sie mit **Delete**. Jobs, die den Agenten mit
einem gelöschten Windows-Konto installieren, tun das nicht mehr. Prüfen Sie vorher die Jobs, die das Konto verwenden.
