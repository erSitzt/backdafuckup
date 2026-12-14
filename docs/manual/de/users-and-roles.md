---
audience: [administrator]
group: administration
order: 40
translated-from: 2980164473d5
---
# Benutzer, Rollen und Anmeldung

Dieses Kapitel ist für Administratoren. Es erklärt, wer sich an der Konsole anmelden darf und was jeder Benutzer tun
darf: lokale Benutzer und ihre Rollen, Objektgruppen und Rollen darauf, SQL publisher, Anmeldung über Active Directory
oder einen Identity Provider und das Audit-Log.

Sie brauchen die Rolle Administrator. **Users & Roles**, **Audit Log** und **Settings** unter **Administration** werden
nur Administratoren angezeigt.

## Wie Rollen funktionieren {#how-roles-work}

Jeder Benutzer hat eine Rolle. Jede Rolle enthält die Rechte der Rollen über ihr in dieser Tabelle:

| Rolle | Darf |
|---|---|
| **Read-only** | Jobs, Sessions und ihre Logs, Restore-Points, das Inventory, die Infrastruktur, die SQL-Server- und Tape-Kataloge und Instant Recoveries sehen. Keine Geheimnisse und keine wiederhergestellten Daten: kein Durchsuchen oder Herunterladen von Dateien, keine Verzeichnis- oder Kubernetes-Objekte. |
| **Restore operator** | Jede Art von Restore: ganze VMs, Namespaces und Cluster, Computer als VMs, Dateien, SQL-Server-Datenbanken (wiederherstellen, bereitstellen, exportieren), Active-Directory-Objekte, von Tape, Instant Recovery. Restore-Sessions stoppen. |
| **Operator** | Dinge ausführen: Jobs und Tape-Jobs starten und pausieren, jede Session stoppen, Restore-Points prüfen, neu scannen und testen, Aktionen an Tape-Libraries. |
| **Administrator** | Dinge ändern: Jobs, Quellen, Repositories, Zugangsdaten, Proxys, Agenten, Storage-Systeme, Tape-Einrichtung, Einstellungen, Benutzer, das gemeinsame Home-Layout. Restore-Points löschen. Geheimnisse sehen, etwa das Registrierungsgeheimnis der Agenten und das Einrichtungsmanifest für Kubernetes. |

- **Der Server prüft jede Anfrage.** Die Konsole graut aus, was die Rolle eines Benutzers nicht erlaubt, und nennt die
  Rolle, die nötig ist. Ein abgelehnter API-Aufruf nennt ebenfalls die nötige Rolle.
- **API-Tokens** handeln mit der aktuellen Rolle ihres Benutzers: Das Token eines Read-only-Benutzers liest, kann aber
  keinen Job starten.
- **Eine Rolle auf einer Objektgruppe** fügt eine Rolle nur für einige VMs, Computer und SQL-Server-Instanzen hinzu.
  Siehe [Objektgruppen](#object-groups).
- **None (roles on groups only)** ist ein Benutzer ohne eigene Rolle, der nur Rollen auf Objektgruppen hat.

Was jede Rolle in der Konsole sieht, ist für jeden Leser in [Was Ihre Rolle darf](your-role.md) beschrieben.

## Benutzer verwalten {#manage-users}

Öffnen Sie **Administration → Users & Roles**. Die Liste zeigt jeden Benutzer mit seiner **Role**, seinen Rollen
**On groups**, wie er sich anmeldet (**Signs in**: lokales Passwort, Active Directory oder Identity Provider) und seiner
letzten Anmeldung (**Last sign-in**). Ihre eigene Zeile ist mit **you** markiert; ein Benutzer, der sich nicht anmelden
kann, ist mit **locked** markiert.

![Users & Roles: lokale Benutzer mit ihren Rollen und Rollen auf Objektgruppen](images/users.png)

Benutzer aus Active Directory oder einem Identity Provider erscheinen hier nach ihrer ersten Anmeldung. Sie fügen sie
nicht von Hand hinzu.

### Einen lokalen Benutzer hinzufügen {#add-a-local-user}

1. Öffnen Sie **Administration → Users & Roles**.
2. Wählen Sie **Add user**.
3. Geben Sie einen **User name** und, wenn Sie möchten, einen **Display name** ein.
4. Geben Sie ein **Password** ein. Mindestens 12 Zeichen.
5. Wählen Sie die **Role**.
6. Wählen Sie **Add**.

Teilen Sie dem Benutzer sein Passwort mit. Er ändert es auf seiner eigenen Kontoseite (siehe
[Das eigene Passwort ändern](#change-your-own-password)).

### Die Rolle eines Benutzers ändern {#change-a-users-role}

Wählen Sie die neue Rolle in der Spalte **Role** des Benutzers. Die API-Tokens des Benutzers handeln sofort mit der
neuen Rolle; seine offenen Konsolen-Sessions folgen innerhalb einer Minute.

> [!NOTE]
> Benutzer aus Active Directory oder einem Identity Provider bekommen ihre Rolle bei jeder Anmeldung neu, aus ihren
> Gruppen oder dem Claim des Providers. Ändern Sie stattdessen dort ihre Gruppenmitgliedschaft.

### Ein neues Passwort setzen {#set-a-new-password}

Nur für einen lokalen Benutzer:

1. Öffnen Sie das Menü des Benutzers (**⋮**) und wählen Sie **Set a new password**.
2. Die Konsole zeigt ein neues Passwort. Wählen Sie **Set it**.
3. Teilen Sie dem Benutzer das neue Passwort mit.

Die anderen Anmeldungen des Benutzers enden. Ein neues Passwort beendet auch eine Sperre nach fehlgeschlagenen
Anmeldungen.

### Einen Benutzer sperren, entsperren oder löschen {#lock-unlock-or-delete-a-user}

Öffnen Sie das Menü des Benutzers (**⋮**):

- **Lock**: Der Benutzer kann sich nicht anmelden, und seine Konsolen-Sessions und API-Tokens funktionieren nicht mehr.
  Nutzen Sie es auch, um einen Benutzer aus Active Directory oder einem Identity Provider fernzuhalten: Er hat hier kein
  Passwort, und ein gelöschter würde bei seiner nächsten Anmeldung neu angelegt.
- **Unlock**: Der Benutzer kann sich wieder anmelden. Das beendet auch eine Sperre nach fehlgeschlagenen Anmeldungen.
- **Delete**: löscht den Benutzer und seine API-Tokens.

Sich selbst können Sie nicht sperren oder löschen.

Ein lokaler Benutzer, der fünfmal ein falsches Passwort eingibt, wird für 15 Minuten gesperrt. **Set a new password**
oder **Unlock** beendet das sofort.

### Der letzte lokale Administrator {#the-last-local-administrator}

Der letzte lokale Benutzer mit der Rolle Administrator, der sich anmelden kann, kann keine andere Rolle bekommen, nicht
gesperrt und nicht gelöscht werden. Er ist der Zugang, wenn das Verzeichnis oder der Identity Provider ausgefallen ist.
Machen Sie zuerst einen anderen lokalen Benutzer zum Administrator.

> [!TIP]
> Behalten Sie einen lokalen Administrator, auch wenn sich alle über Active Directory oder einen Identity Provider
> anmelden, und bewahren Sie sein Passwort an einem sicheren Ort auf.

### Wenn jeder Administrator verloren ist {#when-every-administrator-is-lost}

Führen Sie auf dem Server-Host `reset-admin` mit einem Benutzernamen aus. Es legt diesen lokalen Benutzer an oder setzt
ihn zurück, entsperrt ihn und macht ihn zum Administrator. Es gibt das neue Passwort einmal aus und endet. Es braucht
die Konfiguration des Servers; führen Sie es also auf dem Server-Host als Benutzer des Dienstes oder als Administrator
aus.

Linux:

```bash
sudo -u backdafuckup /opt/backdafuckup/backdafuckup reset-admin admin
```

Windows, in einer als Administrator gestarteten PowerShell:

```powershell
& "$env:ProgramFiles\backdafuckup\backdafuckup.exe" reset-admin admin
```

Das Audit-Log zeichnet es auf. Der Name eines Benutzers aus Active Directory oder einem Identity Provider wird
abgelehnt; wählen Sie einen anderen Namen.

### Das eigene Passwort ändern {#change-your-own-password}

1. Wählen Sie Ihren Namen in der oberen Leiste. Die Seite **Your Account** öffnet sich.
2. Geben Sie Ihr **Current password** ein.
3. Geben Sie das **New password** und **New password again** ein. Mindestens 12 Zeichen.
4. Wählen Sie **Change password**.

Ihre anderen Anmeldungen enden; diese läuft weiter. Benutzer aus Active Directory oder einem Identity Provider ändern
ihr Passwort dort.

### Die Sprache des Handbuchs wählen {#choose-the-manuals-language}

Das Handbuch, die Hilfe jeder Seite und die Tour gibt es auch auf Deutsch. Die Konsole selbst bleibt auf Englisch.

1. Wählen Sie Ihren Namen in der oberen Leiste. Die Seite **Your Account** öffnet sich.
2. Wählen Sie unter **Manual language** **Deutsch** oder **English**.

Die Hilfe wechselt sofort. Die Wahl wird mit Ihrem Benutzer gespeichert und gilt daher auf jedem Gerät, an dem Sie sich
anmelden.

## Objektgruppen {#object-groups}

Eine Objektgruppe ist eine Menge von VMs, Computern und SQL-Server-Instanzen. Eine Rolle auf einer Gruppe gilt nur für
diese Objekte. Zum Beispiel stellt ein Team die VMs seiner eigenen Anwendung wieder her und sonst nichts, oder
Entwickler stellen Datenbanken auf ihren Testinstanzen bereit.

### Eine Objektgruppe anlegen {#create-an-object-group}

1. Öffnen Sie **Administration → Users & Roles**. Die Gruppen stehen unter **Object groups**, unterhalb der Benutzer.
2. Wählen Sie **New group**.
3. Geben Sie einen **Name** und, wenn Sie möchten, eine **Description** ein.
4. Geben Sie unter **Chosen by hand** einen Namen in **Find a VM or computer to add** ein und wählen Sie einen Treffer,
   um ihn hinzuzufügen.
5. Um ein Mitglied auf eine SQL-Server-Instanz zu beschränken, geben Sie die Instanz in **Only this SQL instance** ein.
6. Wählen Sie unter **Rules** **Add a rule** und wählen Sie die **Rule** (siehe unten).
7. Wählen Sie **Preview**. Die Konsole scannt die Verbindungen neu und listet, was die Gruppe jetzt enthält und warum.
8. Wählen Sie **Save**.

| Regel | Trifft zu auf |
|---|---|
| **Name matches** | VMs und Computer, deren Name zu einem Muster mit `*` und `?` passt, ohne Beachtung der Groß- und Kleinschreibung, zum Beispiel `dev-sql-*`. |
| **XCP-ng tag** | XCP-ng-VMs mit diesem Tag, wie Xen Orchestra es zeigt. |
| **vSphere folder** | vSphere-VMs in diesem Ordner und seinen Unterordnern, als Pfad wie `Datacenter/vm/dev`. |
| **Every VM of a connection** | Jede VM eines Pools, vCenters oder einer Hyper-V-Verbindung. |
| **Every computer** | Jeder physische Computer. |

- **Ein Objekt ist in der Gruppe**, wenn ein Mitglied es nennt oder eine Regel auf es zutrifft. Regeln prüfen das
  Inventory so, wie die Seiten unter **Sources** es zeigen. Eine VM, die eben erst ein Tag bekommen hat, zählt: Eine
  Prüfung, die eine VM nicht findet, scannt zuerst neu.
- **Ein Mitglied für eine SQL-Server-Instanz** zählt nur für die SQL-Bereitstellung. Für die anderen Rollen zählt eine
  VM, wenn sie Mitglied ohne Instanz ist oder wenn eine Regel auf sie zutrifft.
- **Eine über ihr Original wiederhergestellte VM** bleibt in den Gruppen der VM, die sie ersetzt hat.
- **Ändern** Sie eine Gruppe mit ihrem Stift-Knopf. **Delete** wird abgelehnt, solange ein Benutzer, eine
  Verzeichnisgruppe oder ein Wert des Identity Providers eine Rolle darauf hat.

### Eine Rolle auf einer Gruppe vergeben {#give-a-role-on-a-group}

1. Öffnen Sie in der Benutzerliste das Menü des Benutzers (**⋮**) und wählen Sie **Give a role on a group**. Sie
   brauchen mindestens eine Objektgruppe.
2. Wählen Sie die **Role**: **Read-only**, **Restore operator**, **Operator** oder **SQL publisher**.
3. Wählen Sie die **Group**.
4. Wählen Sie **Give**.

Die Rolle erscheint als Chip unter **On groups**. Schließen Sie den Chip, um die Rolle wieder zu entziehen. Die offenen
Konsolen-Sessions des Benutzers folgen innerhalb einer Minute.

Rollen, die aus einer Active-Directory-Gruppe oder vom Identity Provider kommen, tragen dessen Namen auf dem Chip und
lassen sich hier nicht entziehen: Ändern Sie die Gruppenmitgliedschaft im Verzeichnis oder die Zuweisung beim Provider.
Die Rolle Administrator wird nur für alles vergeben, nie auf einer Gruppe.

### Was eine Rolle auf einer Gruppe erlaubt {#what-a-role-on-a-group-allows}

Eine Rolle auf einer Gruppe kommt zur eigenen Rolle des Benutzers hinzu. Ein Read-only-Benutzer mit Restore operator auf
der Gruppe web-vms sieht alles und stellt die VMs von web-vms wieder her.

Ein Benutzer ohne eigene Rolle sieht nur die Objekte der Gruppe: ihre Restore-Points, die Jobs, die eines davon
enthalten, die Sessions dieser Jobs und der Restores daraus, ihre Instant Recoveries und ihre SQL-Server-Datenbanken
sowie die Pools und vCenter, in denen sie liegen, als Restore-Ziele. **Home** und die Seiten der Infrastruktur sind für
Benutzer mit eigener Rolle.

| Rolle auf einer Gruppe | Erlaubt, an den VMs und Computern der Gruppe |
|---|---|
| **Read-only** | Sie sehen. |
| **Restore operator** | Eine VM über sich selbst oder als neue VM in den Pool oder das vCenter wiederherstellen, aus dem sie gesichert wurde; ihre Dateien über ihren Agenten in sie zurückschreiben oder sie herunterladen (nicht auf eine Freigabe und nicht über SSH); ihre SQL-Server-Datenbanken wiederherstellen und bereitstellen; Active-Directory-Objekte wiederherstellen, wenn sowohl der gesicherte als auch der laufende Domain Controller in den Gruppen des Benutzers sind; Instant Recovery im eigenen Pool oder vCenter. Restores dieser VMs stoppen. |
| **Operator** | Alles oben Genannte. Einen Job starten, pausieren und fortsetzen und seine Backups stoppen, wenn jede VM und jeder Computer des Jobs in den Gruppen des Benutzers ist. Restore-Points prüfen. |
| **SQL publisher** | SQL-Server-Datenbanken auf den Instanzen der Gruppe bereitstellen und exportieren. Siehe [SQL publisher](#sql-publishers). |

Diese brauchen eine eigene Rolle, nicht eine auf einer Gruppe: einen Computer als VM wiederherstellen (er kommt in einen
frei gewählten Pool), Kubernetes, Restores von Tape und jede Änderung an der Einrichtung. Jobs ändern Administratoren.

## SQL publisher {#sql-publishers}

SQL publisher ist eine Rolle auf Objektgruppen, zum Beispiel für Entwickler. Ein SQL publisher stellt
SQL-Server-Datenbanken aus Restore-Points als neue Datenbanken auf den Instanzen seiner Gruppen bereit, und sonst ändert
sich nichts.

- **Darf:** eine Datenbank aus jedem Restore-Point als neue Datenbank auf einer Instanz seiner Gruppen bereitstellen;
  seine eigenen Bereitstellungen beenden; eine Datenbank als .bak-Datei exportieren und seine eigenen Exporte und die
  Vollbackups des Katalogs herunterladen.
- **Darf nicht:** über eine Datenbank wiederherstellen (eine Bereitstellung überschreibt nie eine), auf einer Instanz
  außerhalb seiner Gruppen bereitstellen, Sessions anderer Benutzer stoppen oder die Dateien eines Restore-Points
  durchsuchen.
- **Sieht** ohne eigene Rolle: nur den Bereich SQL Server. Das Menü zeigt **SQL Server**, **API Tokens**, **Help** und
  **About**, und die Konsole öffnet sich bei den SQL-Server-Datenbanken. Mit einer eigenen Rolle sieht er, was diese
  Rolle sieht.

Restore operator und Operatoren auf einer Gruppe können ebenfalls auf den Instanzen der Gruppe bereitstellen. Jede
Bereitstellung, jeder Export und jeder Download steht im Audit-Log. Wie ein SQL publisher arbeitet, steht in
[SQL-Server-Datenbanken bereitstellen](sql-publishing.md).

Einen SQL publisher einrichten:

1. [Legen Sie eine Objektgruppe an](#create-an-object-group) mit den VMs oder den einzelnen SQL-Server-Instanzen, auf
   denen der SQL publisher bereitstellen darf.
2. [Fügen Sie einen lokalen Benutzer hinzu](#add-a-local-user) mit der Rolle **None (roles on groups only)**, oder
   behalten Sie die Rolle, die der Benutzer hat.
3. [Vergeben Sie eine Rolle auf einer Gruppe](#give-a-role-on-a-group): **SQL publisher** auf dieser Gruppe.

### SQL-Bereitstellung für viele Entwickler einrichten {#set-up-sql-publishing-for-many-developers}

Vergeben Sie die Rolle über den Identity Provider oder Active Directory. Dann muss niemand von Hand eingerichtet werden:
Ein Entwickler bekommt die Rolle bei seiner ersten Anmeldung und verliert sie, wenn er die Gruppe verlässt.

- **Identity provider:** zum Beispiel eine Entra-ID-App-Rolle `backdafuckup.SqlPublisher`, die der Gruppe der
  Entwickler zugewiesen ist. Wählen Sie unter **Administration → Settings**, Reiter **Identity provider sign-in**, unter
  **Roles on object groups** **Add a value**: als **Claim value** `backdafuckup.SqlPublisher`, als **Role**
  **SQL publisher**, unter **On group** die Gruppe Ihrer Entwickler.
- **Active Directory:** Wählen Sie unter **Administration → Settings**, Reiter **Active Directory sign-in**, unter
  **Roles on object groups** **Add a directory group**: die **Directory group (DN)**, als **Role** **SQL publisher** und
  **On group**.

Ein solcher Wert oder eine solche Verzeichnisgruppe genügt allein zur Anmeldung, ohne eigene Rolle. Bei jeder Anmeldung
bekommt der Benutzer die Rollen, die seine Werte oder Gruppen geben, und verliert die, die er nicht mehr hat; Rollen, die
ein Administrator vergeben hat, bleiben, wie sie sind.

## Anmeldung über Active Directory {#sign-in-through-active-directory}

Verzeichniskonten melden sich auf der normalen Anmeldeseite mit ihrem Windows-Passwort an, als `user`, `user@domain`
oder `DOMAIN\user`. Ein Name, der einem lokalen Benutzer gehört, meldet sich weiterhin lokal an. Der Server bittet einen
Domain Controller, das Passwort zu prüfen; er speichert kein Passwort. Der Benutzer wird bei der ersten Anmeldung
angelegt und bekommt seine Rolle bei jeder Anmeldung neu, aus seinen Gruppen.

Sie brauchen:

- Domain Controller, die der Backup-Server über LDAPS (TCP 636) oder StartTLS (TCP 389) erreicht, mit Zertifikaten,
  denen der Server vertraut (siehe [Die Zertifikate der Domain Controller](#the-domain-controllers-certificates));
- eine Gruppe im Verzeichnis für jede Rolle, die Sie auf diese Weise vergeben möchten;
- ein Lookup-Konto, empfohlen: Windows-Zugangsdaten unter **Administration → Credentials**, die das Verzeichnis lesen
  dürfen.

Einrichten:

1. Öffnen Sie **Administration → Settings** und den Reiter **Active Directory sign-in**.
2. Geben Sie die **Domain** ein, zum Beispiel `corp.example.com`.
3. Geben Sie die **Domain controllers** ein, zum Beispiel `dc1.corp.example.com, dc2.corp.example.com`. Leer: der
   Domänenname. Jeder ist ein Hostname oder Host:Port.
4. Wählen Sie die **Encryption**: **LDAPS (636)** oder **StartTLS (389)**.
5. Geben Sie einen **Base DN** ein, wenn Benutzer und Gruppen nur unterhalb einer Stelle gesucht werden sollen.
6. Wählen Sie das **Lookup account**.
7. Geben Sie in das Feld jeder Rolle den Distinguished Name einer Gruppe ein, von **Group for Read-only (DN)** bis
   **Group for Administrator (DN)**, zum Beispiel `CN=bdfu-operators,OU=Groups,DC=corp,DC=example,DC=com`. Lassen Sie
   ein Feld leer, wenn das Verzeichnis diese Rolle nicht vergeben soll.
8. Um Rollen auf Objektgruppen zu vergeben, wählen Sie unter **Roles on object groups** **Add a directory group**.
9. Geben Sie unter **Test** einen **Test user** und sein **Password** ein und wählen Sie **Test**. Ohne Testbenutzer
   wird das Lookup-Konto verwendet. Das Ergebnis hat eine Zeile für jeden Domain Controller und zeigt das Zertifikat
   jedes einzelnen.
10. Schalten Sie den Schalter **On** ein und wählen Sie **Save**.

Wie die Rolle gewählt wird:

- **Verschachtelte Gruppen zählen**, und die höchste Rolle gewinnt.
- **Ein Benutzer in keiner der Gruppen** wird abgelehnt, mit „not in any backdafuckup group of the directory“. Ebenso
  ein deaktiviertes, gesperrtes oder abgelaufenes Konto; die Anmeldeseite zeigt den Grund.
- **Eine Verzeichnisgruppe mit einer Rolle auf einer Objektgruppe** genügt allein zur Anmeldung.

**Das Lookup-Konto** liest jeden Verzeichnisbenutzer alle 15 Minuten neu. Ein Benutzer, der aus dem Verzeichnis
verschwunden, deaktiviert oder in keiner der Gruppen mehr ist, verliert seine Rollen sofort: Seine Konsolen-Session
endet innerhalb einer Minute, und seine API-Tokens handeln ohne Rolle. Jede Änderung steht im Audit-Log. Ohne
Lookup-Konto bekommen Verzeichnisbenutzer keine API-Tokens, und ihre Konsolen-Session endet 12 Stunden nach der
Anmeldung.

**Fehlgeschlagene Anmeldungen:** Die Domain Controller werden in der angegebenen Reihenfolge versucht, je 5 Sekunden;
wenn keiner antwortet, sagt die Anmeldung für jeden, warum. Ein falsches Passwort wird nie an einem zweiten Domain
Controller versucht. Nach mehr als zehn fehlgeschlagenen Anmeldungen für einen Benutzernamen innerhalb von 15 Minuten
muss dieser Name warten. Die eigene Sperre des Verzeichnisses gilt ebenfalls. Das Limit je Client-Adresse steht in der
[Konfigurationsreferenz](configuration.md#sign-in-and-api-tokens).

### Die Zertifikate der Domain Controller {#the-domain-controllers-certificates}

Der Server prüft das Zertifikat eines Domain Controllers selbst, unter Linux und Windows auf dieselbe Weise. Er vertraut
dem Zertifikat, wenn sein Aussteller im Zertifikatsspeicher des Backup-Servers ist und sein Name zum Namen des Domain
Controllers passt, wie Sie ihn eingegeben haben, oder wenn Sie seinen Schlüssel angeheftet haben.

- **Mit einer Enterprise-CA** haben die Domain Controller bereits passende Zertifikate.
- **Ohne eine solche** verwendet ein Domain Controller ein Zertifikat nur dann für LDAPS, wenn es den Zweck Server
  Authentication hat, den vollqualifizierten Namen des Domain Controllers und einen Aussteller, dem der Domain
  Controller selbst vertraut (ein selbstsigniertes muss außerdem in seinem Speicher *Trusted Root* liegen). Starten Sie
  den Dienst AD DS neu, nachdem Sie es hinzugefügt haben.
- **Einen Schlüssel pinnen:** Wählen Sie **Test**. Vergleichen Sie den für das Zertifikat angezeigten SHA-256 mit dem
  Schlüssel auf dem Domain Controller, dann wählen Sie **Pin this key (after checking it on the DC)** und **Save**. Auf
  dem Domain Controller zeigt `certutil -store My` seine Zertifikate; von einer anderen Maschine aus gibt dies denselben
  SHA-256 aus:

  ```bash
  openssl s_client -connect dc1.corp.example.com:636 </dev/null | openssl x509 -pubkey -noout | openssl pkey -pubin -outform der | sha256sum
  ```

## Anmeldung über einen Identity Provider {#sign-in-through-an-identity-provider}

Die Konsole kann Benutzer über einen OpenID-Connect-Provider wie Entra ID oder Keycloak anmelden lassen. Die Anmeldeseite
zeigt dann **Sign in with …** mit dem Namen, den Sie angeben. Der Provider prüft den Benutzer, mit seiner eigenen
Mehr-Faktor-Authentifizierung, und schickt ihn zurück zur Konsole. Der Benutzer wird bei der ersten Anmeldung angelegt
und bekommt seine Rolle bei jeder Anmeldung neu, aus einem Claim des Providers. Solche Benutzer haben hier kein Passwort;
sperren Sie sie in der Benutzerliste, um sie fernzuhalten.

Einrichten:

1. Öffnen Sie **Administration → Settings** und den Reiter **Identity provider sign-in**. Notieren Sie die Callback-URL,
   die er zeigt, zum Beispiel `https://backup01.example.com:9555/signin-oidc`.
2. Registrieren Sie die Konsole bei Ihrem Provider mit dieser Callback-URL (siehe [Entra ID](#entra-id) und
   [Keycloak](#keycloak)).
3. Geben Sie den **Button text: Sign in with …** ein, zum Beispiel `Entra ID`.
4. Geben Sie die **Authority**, die **Client id** und das **Client secret** ein. Ein gespeichertes Secret bleibt
   erhalten, wenn Sie das Feld leer lassen.
5. Geben Sie den **Role claim** ein: `roles` für App-Rollen von Entra ID, `groups` oder `roles` für Keycloak.
6. Geben Sie einen **User name claim** ein, wenn der Benutzername aus einem anderen Claim als dem voreingestellten kommen
   soll.
7. Geben Sie den Claim-Wert für jede Rolle ein, von **Value for Read-only** bis **Value for Administrator**. Lassen Sie
   ein Feld leer, wenn der Provider diese Rolle nicht vergeben soll.
8. Um Rollen auf Objektgruppen zu vergeben, wählen Sie unter **Roles on object groups** **Add a value**.
9. Wählen Sie **Test**. Der Server holt das Discovery-Dokument des Providers und prüft, dass sein Aussteller die
   Authority ist. Nur Provider mit HTTPS werden akzeptiert.
10. Schalten Sie den Schalter **On** ein und wählen Sie **Save**.

Eine geänderte Einstellung wirkt bei der nächsten Anmeldung. Bei mehreren passenden Werten zählt die höchste Rolle. Ein
Benutzer mit keinem der Werte kann sich auf diese Weise nicht anmelden, und die Anmeldeseite sagt, warum.

API-Tokens von Benutzern eines Identity Providers handeln mit der Rolle ihrer letzten Anmeldung. Sie funktionieren nach
30 Tagen ohne Anmeldung an der Konsole nicht mehr und nach einer Anmeldung wieder (siehe die
[Konfigurationsreferenz](configuration.md#sign-in-and-api-tokens)).

### Entra ID {#entra-id}

1. Registrieren Sie eine Anwendung (Single Tenant), Plattform *Web*, mit der Callback-URL als Redirect-URI.
2. Legen Sie ein Client Secret für sie an.
3. Fügen Sie vier App-Rollen hinzu, zum Beispiel `backdafuckup.ReadOnly`, `backdafuckup.RestoreOperator`,
   `backdafuckup.Operator` und `backdafuckup.Administrator`, und eine für jede Rolle auf einer Gruppe, die Sie auf
   diese Weise vergeben möchten, zum Beispiel `backdafuckup.SqlPublisher`.
4. Weisen Sie den App-Rollen unter *Enterprise applications* Benutzer oder Gruppen zu.
5. Geben Sie in der Konsole die Authority so ein, wie das Beispiel im Feld sie zeigt, mit Ihrer Tenant-ID, dann die
   Anwendungs-ID (Client-ID), das Secret, den Role Claim `roles` und die Werte der App-Rollen.

Mit eingeschaltetem *Assignment required* hält Entra ID selbst Benutzer ohne Zuweisung ab (Fehler AADSTS50105).
Verwenden Sie App-Rollen statt des Claims `groups`: Entra ID lässt diesen Claim bei Benutzern in mehr als 200 Gruppen
weg.

### Keycloak {#keycloak}

1. Legen Sie einen Confidential Client mit dem Standard Flow und der Callback-URL als Redirect-URI an.
2. Fügen Sie einen Mapper *Group Membership* hinzu (Claim `groups`, vollständiger Gruppenpfad aus), oder legen Sie
   Client-Rollen in einen Claim `roles`.
3. Geben Sie in der Konsole die Authority `https://keycloak.example.com/realms/<realm>`, die Client-ID, ihr Secret und
   den Role Claim ein.

## Das Audit-Log {#the-audit-log}

**Administration → Audit Log** zeigt, wer was wann von wo getan hat und ob es funktioniert hat.

**Was aufgezeichnet wird:**

- jede Anmeldung, auch fehlgeschlagene mit dem Grund (unbekannter Benutzer, falsches Passwort, gesperrt), nie das
  Passwort;
- die Einrichtung und jede Verwendung von `reset-admin`;
- jede Anfrage, die etwas ändert: Jobs, Quellen, Repositories, Zugangsdaten (nur ihre Namen), Benutzer und Rollen,
  Restores jeder Art, Instant Recoveries, Job-Läufe, gestoppte Sessions, Löschungen;
- jede Anfrage, die wiederhergestellte Daten oder ein Geheimnis herausgibt: Downloads von Dateien und Datenbanken,
  Verzeichnis- und Kubernetes-Objekte, das Einrichtungspaket und das Registrierungsgeheimnis der Agenten, das
  Einrichtungsmanifest für Kubernetes;
- jede abgelehnte Anfrage, mit der Rolle, die sie gebraucht hätte;
- die erste Verwendung eines API-Tokens in jeder Stunde.

Jedes Ereignis hat seine Zeit, den Benutzer und seine Rolle, den Zugangsweg (Konsole, API-Token oder Befehlszeile),
eine Aktion wie `jobs.run` oder `auth.sign-in`, das Ziel und das Ergebnis: **succeeded**, **failed** oder **denied**.
Inhalte von Anfragen werden nie aufgezeichnet.

Ereignisse finden:

1. Wählen Sie die **Time**: **Last 24 hours**, **Last 7 days**, **Last 30 days** oder **All**.
2. Schränken Sie nach **User**, **Action** (dem Anfang einer Aktion, etwa `auth` oder `jobs.run`), **Result** oder
   **Search** (Ziel, Route, Adresse) ein.
3. Drücken Sie Enter oder wählen Sie **Search**. Die neuesten Ereignisse kommen zuerst.
4. Wählen Sie eine Zeile, um ihre Details zu sehen: den **Request**, woher er kam (**From**), die **Target id**, die
   **Session** und das **Detail**.

**Export CSV** lädt die Ereignisse des aktuellen Filters herunter.

- **Aufbewahrung:** Ereignisse werden 365 Tage aufbewahrt und dann gelöscht (siehe die
  [Konfigurationsreferenz](configuration.md#audit-log)). Nichts in der Konsole oder der API ändert oder löscht ein
  Ereignis.
- **Log-Collector:** Jedes Ereignis ist außerdem eine JSON-Zeile in der Datei `audit-<date>.json` neben dem Server-Log
  (`/var/log/backdafuckup/` unter Linux, `%ProgramData%\backdafuckup\logs\` unter Windows). Richten Sie einen
  Log-Collector darauf; für Loki zum Beispiel mit den Labels `app="backdafuckup"` und `stream="audit"`.
