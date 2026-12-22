---
audience: [restore-operator]
group: restore
order: 60
translated-from: fb0882da7277
---
# Active Directory

Dieses Kapitel ist für Benutzer mit der Rolle Restore operator, die einzelne Benutzer, Gruppen, Computer, OUs,
Gruppenrichtlinien und DNS-Einträge aus dem Backup eines Domain Controllers zurückholen, ohne die VM
wiederherzustellen. Sie vergleichen das Backup mit dem Live-Verzeichnis, sehen, was gelöscht oder geändert wurde, und
stellen genau das wieder her.

Sie brauchen:
- die Rolle Restore operator, global oder auf einer Objektgruppe, die sowohl den gesicherten Domain Controller als auch
  den laufenden enthält, auf dem Sie das Backup öffnen;
- einen Restore-Point eines Domain Controllers mit dem Chip **AD** (mit Gastverarbeitung gesichert);
- einen Domain Controller derselben Domäne mit dem backdafuckup-Agenten, online, mit installierten AD-DS-Tools und mit
  derselben Windows-Version wie der gesicherte oder einer neueren;
- einen Domänen-Admin der Domäne (Mitglied von Domain Admins oder Enterprise Admins) als Windows-Zugangsdaten unter
  **Administration → Credentials**.

## Domain Controller sichern {#back-up-domain-controllers}

Dieser Abschnitt ist für Administratoren, die die Backup-Jobs einrichten.

- Sichern Sie Domain Controller mit Gastverarbeitung und der Methode **VSS for every VM**. Mit der Methode
  SQL-Server-Snapshot ist das Verzeichnis nur absturzkonsistent, und die Session warnt.
- Vor jedem Snapshot macht der Agent mit den Windows-eigenen Werkzeugen eine konsistente Kopie des Verzeichnisses, sodass
  der Restore-Point ein sauberes Verzeichnis enthält und Active Directory das Backup verbucht. Dafür braucht es auf dem
  Systemvolume freien Platz für eine weitere Kopie der Verzeichnisdatenbank plus 1 GiB; ohne ihn läuft das Backup ohne
  die Kopie weiter, mit einer Warnung.
- Ein Domain Controller bekommt ein vollständiges VSS-Backup; alle anderen VMs bekommen Copy-only-Backups.
- Ein Domain Controller mit SQL-Server-Datenbanken in einem Job mit SQL-Server-Log-Backups bleibt copy-only, mit einer
  Warnung. Sichern Sie eine solche VM in einem Job ohne Log-Backups.

Der Restore-Point trägt dann den Chip **AD**. Der Filter **Contains → Active Directory** auf
**Restore → Backups & Restore** findet sie alle.

## Das Verzeichnis eines Backups öffnen {#open-the-directory-of-a-backup}

1. [Suchen Sie den Restore-Point](restore.md#find-a-restore-point) des Domain Controllers und wählen Sie **Restore**.
2. Wählen Sie **Active Directory objects**. Die Seite **Active Directory Objects** öffnet sich.
3. Wählen Sie den **Domain controller**, auf dem das Backup geöffnet wird. Die beste Wahl ist der mit der Markierung
   "the backup is from this DC". Domain Controller, die sich nicht nutzen lassen, sagen, warum.
4. Wählen Sie das **Windows account of the domain**: einen Domänen-Admin.
5. Wählen Sie **Open**.

Die Seite zeigt den Fortschritt, während die Verzeichnisdatenbank des Backups auf diesen Domain Controller kopiert und
dort geöffnet wird. Wenn sie bereit ist, nennt der Kopf der Seite den Domain Controller und zeigt, ob der Papierkorb
eingeschaltet ist. Die Reiter **Objects** und **Group policies** listen, was im Backup ist.

Was Sie wissen sollten:
- Die Kopie kommt in einen Ordner auf dem Domain Controller, den nur SYSTEM und Administratoren öffnen können. Sie
  braucht freien Platz für die Datenbank und ihre Logs plus 10 %, mindestens 1 GiB mehr.
- Die Kopie wird schreibgeschützt auf vier freien Ports ab 50000 bereitgestellt. Sie antwortet nur Domain Admins und
  Enterprise Admins. Könnten andere Maschinen den Domain Controller auf 50000–50999 erreichen, sperren Sie diese Ports in
  seiner Windows-Firewall.
- Ein Domain Controller mit einer VM-Generation-ID kann das Backup eines Domain Controllers ohne eine solche nicht
  öffnen. Wählen Sie den Domain Controller, von dem das Backup stammt.
- Das Verzeichnis bleibt offen, wenn Sie die Seite verlassen. Öffnen Sie die Seite für denselben Restore-Point erneut,
  geht es dort weiter.
- Nur wenige Verzeichnisse können gleichzeitig offen sein.

> [!WARNING]
> Die Kopie enthält jeden Passwort-Hash der Domäne. Schließen Sie sie, wenn Sie fertig sind (siehe
> [Das Verzeichnis schließen](#close-the-directory)).

## Objekte finden {#find-objects}

Der Reiter **Objects** listet zuerst, was seit dem Backup gelöscht wurde oder verschwunden ist.

1. Geben Sie einen **Name, account or UPN** ein oder lassen Sie das Feld leer.
2. Wählen Sie die **Kind**: User, Group, Computer, Contact oder OU.
3. Wählen Sie den **State**: **Deleted or gone since the backup**, **Changed since the backup**, **Permissions changed
   since the backup** oder **All**.
4. Wählen Sie **Search**.

Die Suche geht das Backup seitenweise durch. **Search further** setzt sie dort fort, wo sie angehalten hat. Wählen Sie
links im Baum einen Container, um nur diesen Container zu listen; **Whole domain** durchsucht wieder die ganze Domäne.

Jedes Objekt des Backups hat einen Zustand im Live-Verzeichnis:

| Zustand | Bedeutung |
|---|---|
| unchanged | Das Live-Objekt ist wie im Backup. |
| changed | Attribute unterscheiden sich, oder das Objekt wurde verschoben oder umbenannt. |
| deleted | Das Objekt wurde gelöscht und liegt in Deleted Objects: mit allen Attributen, wenn der Papierkorb eingeschaltet ist, sonst als Tombstone. |
| recycled | Gelöscht, und die Lebensdauer gelöschter Objekte des Papierkorbs ist abgelaufen. |
| gone | Ganz aus dem Verzeichnis entfernt, nach Ablauf der Tombstone-Lebensdauer. |

**Permissions changed since the backup** vergleicht den Besitzer, die expliziten Berechtigungseinträge und ob das Objekt
von seinem übergeordneten Objekt erbt; solche Objekte tragen die Markierung *permissions*. Überwachungseinträge zählen
nur in der Ansicht des Objekts.

Attribute, die die Domain Controller selbst pflegen (Anmeldungen, Replikationsdaten), zählen nicht als Änderungen.
Verweise wie `manager` oder `member` werden über das Objekt verglichen, auf das sie zeigen. Ein Verschieben erscheint als
anderer Container; das Umbenennen einer OU ändert nichts darunter.

## Ein Objekt vergleichen {#compare-an-object}

Wählen Sie ein Objekt in der Liste. Seine Ansicht zeigt jedes Attribut im Backup und live, die Gruppenmitgliedschaften
im Backup und live und für jedes Attribut, ob ein Restore es schreiben kann, und falls nicht, den Grund.
**Only differences** blendet die Attribute aus, die gleich sind.

Haken Sie bei einem geänderten Objekt die Attribute an, die zurückgeschrieben werden sollen, und wählen Sie dann
**Restore…**.

Unter den Mitgliedschaften vergleicht **Permissions** die Sicherheitsbeschreibung des Objekts (siehe
[Berechtigungen wiederherstellen](#restore-permissions)).

## Berechtigungen wiederherstellen {#restore-permissions}

Die Ansicht eines Objekts zeigt seine Berechtigungen im Backup neben den Live-Berechtigungen:

- **Owner** und **Inherits from the parent**, jeweils mit dem Wert im Backup und dem Live-Wert;
- die Berechtigungseinträge: wer, erlauben oder verweigern, die Rechte und wofür sie gelten (zum Beispiel *Reset
  Password* für *Descendant user objects*), jeweils markiert mit *both*, *only in the backup* oder *only live*;
- die **Audit entries** genauso.

Geerbte Einträge erscheinen zur Information ausgegraut: Sie folgen den Berechtigungen des übergeordneten Objekts; um sie
zu ändern, stellen Sie das übergeordnete Objekt wieder her.

So schreiben Sie Berechtigungen auf ein Objekt zurück, das live existiert:

1. Öffnen Sie das Objekt.
2. Haken Sie an, was geschrieben werden soll. Einträge nur im Backup sind angehakt: Sie werden hinzugefügt. Einträge nur
   live bleiben, außer Sie haken sie an: Dann werden sie entfernt. Haken Sie **Owner** oder **Inherits from the parent**
   an, um sie wie im Backup zu setzen.
3. Wählen Sie **Restore…** und machen Sie weiter wie unter [Objekte wiederherstellen](#restore-objects).

Der Domain Controller berechnet die geerbten Einträge neu. Der Restore sortiert die expliziten Einträge: Verweigern vor
Erlauben. Wenn Sie in der Liste mehrere Objekte mit der Markierung *permissions* anhaken, bekommt jedes alle seine
expliziten Einträge, seinen Besitzer und seine Vererbung wie im Backup. Ein Objekt, das zurückkommt (gelöscht oder
verschwunden), bekommt sie ebenfalls aus dem Backup.

Überwachungseinträge zu lesen und zu schreiben braucht das Recht „Verwalten von Überwachungs- und
Sicherheitsprotokollen", das Domänenadministratoren auf Domain Controllern haben. Ohne es sagt die Ansicht das, und nur
die Berechtigungen werden verglichen.

Objekte mit `adminCount` 1 schützt AdminSDHolder: Innerhalb einer Stunde ersetzt der Domain Controller mit der PDC-Rolle
ihre Berechtigungen durch die von `CN=AdminSDHolder,CN=System`. Die Ansicht und die Vorschau warnen davor. Stellen
Sie stattdessen die Berechtigungen von AdminSDHolder selbst wieder her, oder nehmen Sie das Objekt vorher aus den
geschützten Gruppen.

## Objekte wiederherstellen {#restore-objects}

1. Haken Sie die Objekte in der Liste an (oder öffnen Sie eines und haken Sie seine Attribute an).
2. Wählen Sie **Restore…**.
3. Wählen Sie die Optionen:
   - **Re-create objects that are gone**: legt verschwundene Objekte aus dem Backup neu an.
   - **Add group memberships back**.
   - **Move moved objects back**: verschiebt ein Objekt an seinen alten Platz zurück und benennt es zurück.
   - **Container for objects whose container is gone**: leer überspringt solche Objekte.
   - **New password for accounts without one**: leer lässt wiederhergestellte Konten deaktiviert, und sie müssen das
     Passwort bei der nächsten Anmeldung ändern. Es wird nie gespeichert.
4. Lesen Sie die **Preview**. Sie listet jeden Schreibvorgang mit dem Objekt, dem alten und dem neuen Wert; noch wird
   nichts geschrieben. Wenn Sie eine Option ändern, wählen Sie danach **Update**.
5. Geben Sie den Namen der Live-Domäne in das Bestätigungsfeld ein.
6. Wählen Sie **Restore**.

Der Restore läuft als Session der Art AD restore, mit einer Aufgabe pro Objekt und jedem Schreibvorgang in ihrem Log.
Eine Meldung mit **Show session** bestätigt den Start. Suchen Sie erneut, wenn sie fertig ist, um die neuen Zustände zu
sehen.

## Was ein Restore tut {#what-a-restore-does}

- Gelöscht, Papierkorb eingeschaltet: Das Objekt kommt mit seiner objectGUID und SID, seinen Attributen, Verweisen und
  seinem Passwort zurück.
- Gelöscht ohne Papierkorb oder recycled: Das Objekt kommt mit seiner objectGUID und SID zurück. Die Attribute, die der
  Tombstone verloren hat, werden aus dem Backup geschrieben, und es wird wieder in seine Gruppen aufgenommen. Ein Konto
  bekommt das Passwort, das Sie eingegeben haben, und wird wie im Backup aktiviert; ohne Passwort bleibt es deaktiviert.
- Verschwunden: Mit **Re-create objects that are gone** wird das Objekt mit seinen Attributen und Mitgliedschaften neu
  angelegt. Es bekommt eine neue objectGUID und SID: Einträge für es in den Berechtigungen anderer Objekte und Verweise
  aus anderen Domänen folgen nicht. Seine eigenen Berechtigungen werden wie im Backup geschrieben. Ein neu angelegter
  Computer muss der Domäne erneut beitreten. Die Vorschau und das Log sagen das.
- Geändert: Die gewählten Attribute werden zurückgeschrieben. Ein Verweis auf ein Objekt, das live nicht existiert, wird
  mit einer Warnung übersprungen.
- Übergeordnete Objekte werden vor ihren untergeordneten wiederhergestellt, und Verweise können auf Objekte zeigen, die
  im selben Lauf wiederhergestellt werden.

Ein Restore mit **Restore…** tut nie Folgendes:
- ein Live-Objekt löschen;
- Passwörter oder SID-History aus dem Backup schreiben (Passwörter holt nur ein autoritativer Restore zurück, siehe
  [Autoritativ wiederherstellen](#restore-authoritatively));
- Berechtigungen schreiben, die Sie nicht gewählt haben (außer bei Objekten, die zurückkommen, siehe
  [Berechtigungen wiederherstellen](#restore-permissions));
- Verweise mit Binärdaten schreiben;
- die Konfigurationspartition anfassen, außer Standorten, Subnetzen, Standortverknüpfungen, Brücken und Transporten
  (siehe [Standorte wiederherstellen](#restore-sites)) und den Verknüpfungen von Gruppenrichtlinien an Standorten;
- die Serverobjekte von Domain Controllern, ihre NTDS Settings oder ihre Verbindungen anfassen;
- andere Domänen der Gesamtstruktur anfassen;
- DNS-Zonen oder -Einträge schreiben, außer denen, die im Reiter **DNS** gewählt sind (siehe
  [DNS-Zonen und -Einträge wiederherstellen](#restore-dns)).

Der Restore schreibt als das Konto, mit dem Sie das Verzeichnis geöffnet haben, sodass die eigenen Berechtigungen und
die Überwachung der Domäne gelten.

## Autoritativ wiederherstellen {#restore-authoritatively}

Ein autoritativer Restore holt Objekte genau so zurück, wie sie im Backup sind, mit ihren Passwörtern, auf jeden Domain
Controller der Domäne. Nur Administratoren können ihn starten. Nutzen Sie ihn, wenn:
- Konten mit ihrem damaligen Passwort zurückkommen müssen, zum Beispiel nach einer Massenänderung oder einem Löschen
  ohne Papierkorb;
- eine ganze Organisationseinheit mit allem darunter zurückgehen soll.

Für alles andere nehmen Sie **Restore…**: Das arbeitet Objekt für Objekt, und Active Directory läuft weiter.

1. Öffnen Sie einen Restore-Point des Domain Controllers auf genau diesem Domain Controller.
2. Haken Sie die Objekte im Reiter **Objects** an. Eine Organisationseinheit oder ein Container bringt alles darunter
   mit.
3. Wählen Sie **Restore authoritatively…**.
4. Lesen Sie **Can this be done?**, **What comes back** und **Risks and limits**. Noch wird nichts geändert.
5. Geben Sie den Namen des Domain Controllers in das Bestätigungsfeld ein.
6. Wählen Sie **Restore authoritatively**. Die Session zeigt jeden Schritt.

Was passiert: Der Agent hält Active Directory auf dem Domain Controller an, tauscht dessen Datenbank gegen die aus dem
Backup, kennzeichnet die gewählten Objekte als maßgeblich und startet Active Directory wieder. Die anderen Domain
Controller übernehmen die gewählten Objekte und bringen alles andere wieder auf den aktuellen Stand. Danach fügt der
Agent fehlende Gruppenmitgliedschaften hinzu.

Active Directory steht meist weniger als eine Minute, bei einer großen Datenbank länger; DNS auf diesem Domain
Controller kann eine weitere Minute brauchen. Die Computer nutzen solange die anderen Domain Controller.

### Was erfüllt sein muss {#what-must-be-true}

Eine Prüfung mit **Not possible** lässt sich nicht übergehen: Jede davon schützt die Domäne.

- Andere Domain Controller: Mindestens ein weiterer beschreibbarer Domain Controller der Domäne antwortet.
- Das Backup ist von diesem Domain Controller, und er ist kein schreibgeschützter.
- Kopie der Datenbank: Der Restore-Point enthält die konsistente Kopie, die Windows bei der Gastverarbeitung anlegt.
- Alter des Backups: Es ist jünger als die Zeit, die die Gesamtstruktur gelöschte Objekte aufbewahrt (die
  Tombstone-Lebensdauer, standardmäßig 60 oder 180 Tage, oder die Lebensdauer gelöschter Objekte, wenn sie kürzer ist).
- Replikation: Die letzte Replikation jeder Partition hat in beide Richtungen funktioniert.
- Änderungen auf diesem Domain Controller sind auch auf einem anderen. Der Restore wartet bis zu zwei Minuten darauf.
- Freier Platz: Auf dem Laufwerk der Datenbank ist Platz für eine zweite.
- Andere Arbeiten: Auf dem Domain Controller läuft weder ein Backup noch ein anderer Restore.
- Gewählte Objekte: eigene Benutzer, Gruppen, Computer und Organisationseinheiten. Abgelehnt werden die Domäne selbst,
  Objekte, die zu Windows gehören, Konten von Domain Controllern und das Konto, mit dem Sie das Verzeichnis geöffnet
  haben.

### Nur ein Domain Controller {#only-one-domain-controller}

Mit einem einzigen Domain Controller ist ein autoritativer Restore nicht möglich. Die Datenbank des Backups ersetzt das
ganze Verzeichnis, und kein anderer Domain Controller könnte zurückbringen, was neuer ist: Alle seit dem Backup
angelegten oder geänderten Benutzer, Passwörter, Gruppen und Computer gingen verloren. Nehmen Sie stattdessen einen
dieser Wege:
- [Objekte wiederherstellen](#restore-objects): Alles andere bleibt, wie es ist; ohne Papierkorb gelöschte Konten
  brauchen ein neues Passwort.
- [Einen ganzen Domain Controller wiederherstellen](#restore-a-whole-domain-controller): Die gesamte Domäne geht auf den
  Zeitpunkt des Backups zurück.

### Risiken und Grenzen {#risks-and-limits}

- Es gibt kein Rückgängig. Alle Änderungen an den gewählten Objekten seit dem Backup gehen verloren.
- Benutzer melden sich mit dem Passwort vom Zeitpunkt des Backups an.
- Computer, die ihr Passwort seit dem Backup geändert haben (standardmäßig alle 30 Tage), verlieren ihre
  Vertrauensstellung zur Domäne. Reparieren Sie sie am Computer mit `Test-ComputerSecureChannel -Repair`, oder nehmen
  Sie ihn neu in die Domäne auf. Der Dialog nennt diese Computer.
- Objekte, die seit dem Backup in einem gewählten Container angelegt wurden, bleiben. Attribute, die vor dem Backup nie
  gesetzt waren und seither gefüllt wurden, behalten ihren Wert, und seither hinzugefügte Gruppenmitglieder bleiben.
- Eine Änderung auf dem Domain Controller in den letzten Sekunden, bevor Active Directory anhält, kann verloren gehen.

Schlägt etwas fehl, bevor Active Directory mit der Datenbank des Backups läuft, setzt der Agent die eigene Datenbank des
Domain Controllers wieder ein, auch nach einem Neustart des Computers. Die alte Datenbank bleibt im Ordner
`bdfu-previous` neben der Datenbank, bis die Replikation wieder funktioniert; dann löscht der Agent sie.

## Gruppenrichtlinien wiederherstellen {#restore-group-policies}

1. Öffnen Sie den Reiter **Group policies**. Jede Richtlinie zeigt ihre **Links in the backup** (Domäne, OUs und
   Standorte, mit *not linked live* markiert, wo die Verknüpfung jetzt fehlt) und ihren **WMI filter**.
2. Haken Sie die Richtlinien an, die wiederhergestellt werden sollen. Unter **WMI filters** können Sie auch Filter
   anhaken, um sie für sich wiederherzustellen, zum Beispiel einen, den keine Richtlinie verwendet.
3. Lassen Sie **Add the links back** eingeschaltet, um die Verknüpfungen, die das Backup an der Domäne, den OUs und den
   Standorten hatte, dort hinzuzufügen, wo sie fehlen.
4. Lassen Sie **Bring the WMI filter back** eingeschaltet, um den WMI-Filter jeder Richtlinie wiederherzustellen, wenn
   er gelöscht, verschwunden oder geändert ist.
5. Wählen Sie **Restore…**.
6. Lesen Sie die **Preview**.
7. Geben Sie den Namen der Live-Domäne in das Bestätigungsfeld ein.
8. Wählen Sie **Restore**.

Ein Restore holt die Dateien der Richtlinie in SYSVOL und ihren Container im Verzeichnis zurück, mit ihren
Berechtigungen aus dem Backup. Die aktuellen Dateien werden beiseitegelegt, bis der Restore fertig ist, und kommen
zurück, wenn er fehlschlägt. Die Version der Richtlinie steigt, sodass die Clients sie erneut anwenden und die
DFS-Replikation sie repliziert. Eine verschwundene Richtlinie wird mit derselben ID neu angelegt.

Ein WMI-Filter ist ein Objekt der Domäne: Ein gelöschter kommt aus Deleted Objects zurück, ein verschwundener wird mit
derselben ID neu angelegt, sodass die Richtlinien, die ihn nennen, ihn wiederfinden. Ein geänderter bekommt seinen
Namen und seine Abfragen aus dem Backup.

Standorte liegen in der Konfigurationspartition der Gesamtstruktur. Eine Richtlinie mit einem Standort zu verknüpfen,
braucht dort Rechte, zum Beispiel als Mitglied der Enterprise Admins. Lehnt der Domain Controller ab, wird die
Richtlinie trotzdem wiederhergestellt, und das Protokoll nennt den Standort.

## DNS-Zonen und -Einträge wiederherstellen {#restore-dns}

Der Reiter **DNS** listet die in Active Directory gespeicherten DNS-Zonen, gruppiert nach ihrem Speicherort: **Domain**
(DomainDnsZones), **Forest** (ForestDnsZones), **Legacy** (der System-Container der Domäne) und andere
Anwendungspartitionen. Jede Zone hat einen Zustand, wie Objekte ihn haben. In Dateien gespeicherte Zonen sind nicht im
Verzeichnis und werden nicht gelistet.

Öffnen Sie das Backup auf einem Domain Controller, der DNS-Server für die benötigten Zonen ist. Er muss die Partition
der Zone enthalten; sonst ist die Zone als nicht verfügbar markiert, und der Hinweis nennt die Partition.

So stellen Sie Einträge oder Einstellungen einer Zone wieder her:
1. Öffnen Sie den Reiter **DNS** und wählen Sie links die Zone.
2. Haken Sie unter **Settings** die geänderten Einstellungen an, die zurückgeschrieben werden sollen, etwa dynamische
   Updates oder Alterung.
3. Unter **Names** zeigt die Liste die Namen, die geändert, gelöscht oder verschwunden sind. **State** → **All** zeigt
   jeden Namen; **Search further** sucht weiter im Backup.
4. Haken Sie die Namen an, die wiederhergestellt werden sollen. Jeder Name listet seine Einträge:
   - nur im Backup: angehakt, der Restore fügt ihn hinzu;
   - nur live: nicht angehakt, haken Sie ihn an, um ihn zu entfernen;
   - in beiden, mit anderer TTL oder anderer Art (statisch oder dynamisch): haken Sie ihn an, um ihn wie im Backup
     zurückzuschreiben;
   - in beiden und gleich: nichts zu wählen.

   Ein angehakter Eintrag hakt auch seinen Namen an.
5. Wählen Sie **Restore…**, lesen Sie die **Preview**, geben Sie den Namen der Live-Domäne in das Bestätigungsfeld ein
   und wählen Sie **Restore**.

Um eine ganze gelöschte Zone wiederherzustellen, wählen Sie sie (Zustand deleted, recycled oder gone) und wählen Sie
**Restore…**. Sie kommt mit allen Namen und Einstellungen zurück.

Was ein DNS-Restore tut:
- Ein Name, den der DNS-Server als gelöscht markiert hat (tombstoned) oder der in Deleted Objects liegt, kommt zurück.
  Ein verschwundener Name wird neu angelegt.
- Einträge behalten ihre TTL aus dem Backup. Dynamische Einträge bekommen die aktuelle Zeit als Zeitstempel, damit die
  Alterung sie nicht sofort entfernt; statische Einträge bleiben statisch.
- Ein Name ohne verbleibende Einträge wird als gelöscht markiert, wie es der DNS-Server tut.
- Die Seriennummer der Zone steigt über die des DNS-Servers auf dem Domain Controller, und dieser Server liest die Zone
  sofort aus dem Verzeichnis. Wenn er das nicht kann, sagt es das Protokoll, und er liest die Änderung bei seiner
  nächsten Abfrage des Verzeichnisses (standardmäßig alle 3 Minuten). Andere DNS-Server bekommen die Änderung über die
  Active-Directory-Replikation.
- Eine gelöschte Zone, die zurückkommt, wird bei der nächsten Abfrage des DNS-Servers geladen. Eine verschwundene Zone
  wird mit einer neuen ID neu angelegt: Ihre Berechtigungen sind die Standardwerte des Containers, nicht die aus dem
  Backup.
- Eine Zone, deren Name live in einer anderen Partition existiert, wird nicht wiederhergestellt, weil zwei Zonen
  desselben Namens in Konflikt stehen.

## Standorte wiederherstellen {#restore-sites}

Der Reiter **Sites** listet die Standorte der Konfigurationspartition der Gesamtstruktur im Backup, jeden mit seinem
Zustand live:

- **Site**, mit Beschreibung oder Ort; ein Standort nennt die Domain Controller, die er hatte und die live fehlen;
- **Subnet**, mit seinem Standort;
- **Site link (IP)** oder **(SMTP)**, mit seinen Standorten, Kosten und dem Replikationsintervall;
- **Site link bridge**, mit ihren Standortverknüpfungen;
- **Transport**, mit **Bridge all site links**.

Wo sich das Live-Objekt unterscheidet, zeigt die Zeile die Live-Werte und die Attribute, die sich unterscheiden.
**Only differences** blendet aus, was wie im Backup ist. Wählen Sie eine Zeile, um alle ihre Attribute und
Berechtigungen zu sehen, wie bei einem Objekt der Domäne.

1. Haken Sie die Objekte an, die wiederhergestellt werden sollen.
2. Wählen Sie **Restore…**.
3. Lassen Sie **Re-create objects that are gone** eingeschaltet, um verschwundene Objekte neu anzulegen.
4. Lesen Sie die **Preview**, geben Sie den Namen der Live-Domäne in das Bestätigungsfeld ein und wählen Sie
   **Restore**.

Standorte kommen vor Subnetzen und Standortverknüpfungen zurück, sodass die Subnetze und Standortverknüpfungen wieder
auf sie zeigen. Bei eingeschaltetem Papierkorb ist ein gelöschter Standort, der zurückkommt, von selbst wieder in seinen
Subnetzen und Standortverknüpfungen. Ein gelöschter Standort kommt mit seinen NTDS Site Settings und seinem
Servers-Container zurück, ein verschwundener wird mit ihnen neu angelegt. Die Domain Controller selbst werden nicht
wiederhergestellt: Ein Domain Controller trägt sich selbst im Standort seines Subnetzes ein, oder Sie verschieben ihn in
Active Directory Sites and Services.

Die Konfigurationspartition gehört der Gesamtstruktur. Dort zu schreiben braucht Enterprise Admins oder auf den
Standorten delegierte Rechte; lehnt der Domain Controller ab, nennt das Log das Objekt und den Domain Controller. Die
Änderung repliziert auf jeden Domain Controller der Gesamtstruktur.

## Das Verzeichnis schließen {#close-the-directory}

Wählen Sie oben auf der Seite **Close**. Die Kopie auf dem Domain Controller wird gelöscht.

Sie wird auch gelöscht:
- nach 60 Minuten ohne Nutzung (Voreinstellung);
- wenn der Backup-Server neu startet;
- wenn der Agent auf dem Domain Controller neu startet.

Die Session der Art AD explore unter **History** protokolliert, wer was geöffnet hat, jedes Objekt, das sich jemand
angesehen hat, und das Schließen. **Stop** an dieser Session schließt das Verzeichnis ebenfalls. Lässt sich ein Ordner
nicht löschen, nennt das Log des Agenten seinen Pfad; ein Administrator löscht ihn von Hand.

## Einen ganzen Domain Controller wiederherstellen {#restore-a-whole-domain-controller}

Stellen Sie die VM wie jede andere wieder her ([Eine ganze VM wiederherstellen](restore-vm.md)). Beachten Sie dabei
diese Punkte:

- Eine neue VM-Generation-ID: Die wiederhergestellte VM bekommt eine neue VM-Generation-ID. Bei ihrem ersten Start
  stellt Windows Active Directory nicht autoritativ wieder her: Es bekommt eine neue Invocation-ID, verwirft seinen
  RID-Pool und übernimmt die neueren Änderungen von den anderen Domain Controllern. Seit dem Backup gelöschte Objekte
  kommen so nicht zurück; stellen Sie sie als Objekte oder [autoritativ](#restore-authoritatively) wieder her.
- Die Session prüft das: Die Restore-Session protokolliert die alte und die neue ID. Fehlt die ID oder ist sie
  unverändert, warnt sie: Starten Sie die VM ohne Netzwerk und behandeln Sie den Fall von Hand.
- Eine VM ohne Generation-ID: Eine VM, die aus einer Vorlage ohne eine solche ID angelegt wurde, hat keine, und ihre
  wiederhergestellten Kopien bekommen auch keine. Jedes Backup eines solchen Domain Controllers endet mit einer Warnung,
  und der Restore-Assistent warnt. Legen Sie Domain Controller aus einer Vorlage mit VM-Generation-ID an; die
  Windows-Vorlagen von XCP-ng haben eine. Unter XCP-ng prüft ein Administrator eine VM mit
  `xe vm-param-get uuid=<vm> param-name=generation_id`.
- Eine Kopie neben dem Original hat denselben Namen, dieselben Adressen und dasselbe Computerkonto. Verbinden Sie sie
  nur mit einem isolierten Netzwerk; der Assistent und die Session warnen, wenn sie eingeschaltet wird.
- Nicht für Domain Controller: schnelles Zurücksetzen (vSphere und Hyper-V) und Fortsetzen mit Arbeitsspeicher. Beides
  ließe den Domain Controller in der Zeit zurückgehen, ohne dass Active Directory es bemerkt.

Was backdafuckup nicht übernimmt:
- Die Wiederherstellung einer ganzen Gesamtstruktur. Folgen Sie dem Leitfaden Active Directory Forest Recovery von
  Microsoft.
