---
audience: [administrator, operator]
group: back-up
order: 16
translated-from: 78dc04a8a826
---
# Physische Computer

Der backdafuckup-Agent sichert auch den Windows-Computer, auf dem er läuft: physische Arbeitsplätze und Server oder eine
VM auf einem Hypervisor, den dieser Server nicht direkt sichert (Hyper-V, Proxmox und ähnliche). Er speichert jeden
festen Datenträger als Image, ein Restore-Point enthält also den ganzen Computer. Oder er sichert gewählte Ordner, Datei
für Datei.

Zum Installieren von Agenten, Hinzufügen von Computern und Anlegen von Computer-Jobs brauchen Sie die Rolle
Administrator. Operatoren starten die Jobs und verfolgen sie. Die Computer brauchen:
- Windows Server 2016 oder neuer oder Windows 10 oder 11 (ältere Systeme brauchen .NET Framework 4.8, siehe
  [Was der Agent braucht](guest-agents.md#what-the-agent-needs));
- einen Netzwerkweg zum Backup-Server auf TCP 9555 (siehe [Voraussetzungen und Netzwerk-Ports](requirements.md));
- wenn das Repository des Jobs auf einem Backup-Proxy liegt: einen Netzwerkweg zu diesem Proxy auf TCP 9556, damit die
  Daten direkt dorthin gehen, für ganze Computer und für Ordner (ohne ihn gehen die Daten über den Backup-Server);
- für die Installation aus der Konsole: SMB (Port 445) und die Administratorfreigabe `ADMIN$` offen für den
  Backup-Server und ein Windows-Administratorkonto unter **Administration → Credentials**.

## Den Agenten auf Computern installieren {#install-the-agent-on-computers}

1. Öffnen Sie **Sources → Computers**.
2. Geben Sie unter **Install the agent on computers** die **Host names or addresses** ein, getrennt durch Kommas oder
   Leerzeichen, zum Beispiel `pc-017, fs02.example.com`.
3. Wählen Sie den **Windows administrator**.
4. Wählen Sie **Install**. Die Session der Installation öffnet sich.

Die Session kopiert den Agenten über SMB und wartet, bis sich jeder Agent beim Server meldet. Ein lokales
Administratorkonto braucht `LocalAccountTokenFilterPolicy` auf dem Computer (siehe
[Konten für die Push-Installation](guest-agents.md#accounts-for-the-push-installation)).

Statt der Push-Installation können Sie den Agenten mit dem Setup-Paket, per Gruppenrichtlinie oder Softwareverteilung
installieren: siehe [Mit dem Setup-Paket installieren](guest-agents.md#install-with-the-setup-package). Endpoint-Schutz
kann die Push-Installation melden; siehe
[Microsoft Defender for Endpoint](guest-agents.md#microsoft-defender-for-endpoint).

Ein Computer erscheint beim ersten Kontakt seines Agenten in der Liste, markiert als "discovered". Ein Agent in einer VM
eines verbundenen Pools oder vCenters ist ein Gast-Agent; er erscheint hier nur, wenn Sie ihn hinzufügen.

## Den Rechner eines Agenten als Computer hinzufügen {#add-an-agents-machine-as-a-computer}

Fügen Sie den Rechner eines Agenten von Hand hinzu, wenn seine VM auf einem Hypervisor läuft, der nicht verbunden ist,
oder um Computer-Backups mit einer VM zu testen.

1. Öffnen Sie **Sources → Computers**.
2. Wählen Sie unter **Add an agent's machine as a computer** den **Agent**.
3. Wählen Sie **Add**.

Der Abschnitt erscheint nur, wenn es einen Agenten gibt, der noch kein Computer ist. Eine VM eines verbundenen Pools
wird weiterhin von ihren VM-Jobs als VM gesichert.

## Die Liste der Computer {#the-list-of-computers}

**Sources → Computers** listet jeden Computer mit Betriebssystem, Hardware, Agent und letztem Backup und ob er entdeckt
oder von Hand hinzugefügt wurde.

- Der Agent ist **online** oder **offline**, mit der Zeit, zu der er zuletzt gesehen wurde. "updating" heißt, dass sich
  der Agent vom Server aktualisiert; bis dahin kann er seinen Computer nicht sichern.
- Ein Computer bleibt derselbe, wenn der Agent neu installiert oder der Computer umbenannt wird: backdafuckup erkennt die
  Windows-Installation, seine Restore-Points bleiben also eine Kette.
- Ein Computer ohne Backup hat **New job for it** in seiner Zeile.

## Computer sichern {#back-up-computers}

1. Wählen Sie auf **Sources → Computers** **New computer job** oder **New job for it** in der Zeile eines Computers.
2. Der Job-Editor öffnet sich mit **Computers** gewählt. Folgen Sie
   [Einen Backup-Job anlegen](backup-jobs.md#create-a-backup-job).
3. Wählen Sie unter **Storage and processing**, was gesichert wird und wie die Computer behandelt werden (siehe
   [Computer-Jobs](backup-jobs.md#computer-jobs)).

Sie können einen Computer-Job auch unter **Backup Jobs** mit **New job** anlegen und **Computers** als das wählen, was
der Job sichert.

Die Sessions von Computer-Jobs laufen neben denen der VM-Jobs, ein Lauf, der auf Computer wartet, hält die VM-Jobs also
nicht auf. Wie viele Computer-Sessions gleichzeitig laufen, wird in der [Konfigurationsreferenz](configuration.md)
eingestellt.

### Wie ein Lauf abläuft {#how-a-run-works}

1. Der Server fordert beim Agenten ein Backup an. Der Agent macht Schattenkopien der Volumes des Computers mit allen
   VSS-Writern (SQL Server, Active Directory, die Registry und andere).
2. Für jeden Datenträger liest er die Partitionstabelle und jedes Volume aus seiner Schattenkopie. Er liest nur belegte
   Cluster; freie Cluster und die Auslagerungs-, Swap- und Ruhezustandsdateien werden als Nullen gespeichert.
3. Er berechnet einen Hash jedes Chunks und bietet die Chunks dem Server an. Der Server fordert nur Chunks an, die das
   Repository noch nicht hat; der Agent komprimiert und sendet nur diese.
4. Sobald der Restore-Point gespeichert ist, schließt der Agent das VSS-Backup ab und verwirft die Schattenkopien.

Jeder Lauf liest also alle belegten Daten auf dem Computer, sendet aber nur, was sich geändert hat. Das Session-Log sagt
"read in full and compared by hash with the previous restore point". Der Agent liest einen Datenträger nach dem anderen.

### Repository auf einem Backup-Proxy {#repository-on-a-backup-proxy}

Liegt das Repository des Jobs auf einem Backup-Proxy, sendet der Agent die Chunks jedes Datenträgers direkt an diesen
Proxy, auf TCP 9556. Sie gehen nicht über den Backup-Server. Der Server bekommt trotzdem die Hashes, entscheidet, welche
Chunks gesendet werden, und speichert den Restore-Point. Der Agent versucht alle Adressen des Proxys gleichzeitig. Eine
Adresse in einem der eigenen Subnetze des Computers kommt zuerst. Das Session-Log nennt den Proxy und die Adresse für
jeden Datenträger und für jedes Volume eines Ordner-Backups.

Kann der Agent den Proxy nicht erreichen oder bricht die Verbindung während eines Datenträgers oder Volumes ab, geht der
Rest des Laufs über den Backup-Server. Das Session-Log zeigt eine Warnung mit jeder Adresse und ihrem Fehler. Der nächste
Lauf versucht es wieder mit dem Proxy.

Agenten und Proxys einer älteren Version senden über den Backup-Server, und das Session-Log sagt das. Aktualisieren Sie
sie unter **Guest Agents** und **Backup Proxies**. Bei einem Ordner-Backup sendet ein älterer Agent den Inhalt der
Dateien über den Backup-Server, auch wenn er Datenträger direkt sendet.

Ein Ordner-Backup macht Schattenkopien nur der Volumes der Ordner und liest die Ordner Datei für Datei. Eine seit dem
letzten Lauf unveränderte Datei wird nicht noch einmal gelesen. Junctions und symbolische Links werden mit ihrem Ziel
festgehalten, nicht verfolgt. Dateiberechtigungen, Attribute und alternative Datenströme werden nicht behalten.

### Bekannte Ordner und OneDrive {#known-folders-and-onedrive}

Ein Ordner-Backup kann die bekannten Ordner jedes Benutzerprofils nennen: Desktop, Documents, Pictures, Downloads,
Music, Videos und Favorites. Der Agent schlägt nach, wo jedes Profil sie aufbewahrt, so wie Windows es tut. Ein Ordner,
den OneDrive oder eine Richtlinie verschoben hat, wird an seinem neuen Ort gefunden, zum Beispiel
`C:\Users\alice\OneDrive - Contoso\Documents`.

- Jedes Profil auf dem Computer zählt, auch das von Benutzern, die nicht angemeldet sind. Der Agent liest ihre
  Einstellungen aus einer Kopie ihrer Registry-Datei, eine Anmeldung in diesem Moment wird also nicht gestört.
- Das Session-Log hat eine Zeile pro Profil: wo jeder Ordner liegt, "(OneDrive)" für einen Ordner im OneDrive-Ordner des
  Profils, und welche Ordner das Profil nicht hat.
- Ein Ordner auf einer Freigabe (`\\server\…`) liegt nicht auf dem Computer: Das Log warnt und lässt ihn aus. Sichern
  Sie die Freigabe stattdessen auf ihrem Fileserver. Ebenso geht es einem Ordner, dessen Pfad eine Variable nennt, die
  der Computer nicht hat.
- Ein Profil, dessen Einstellungen sich nicht lesen lassen, bekommt seine Standardordner, mit einer Warnung.
- Ein älterer Agent sichert nur die weiteren Ordner des Jobs, und ein Job nur mit bekannten Ordnern schlägt fehl, bis der
  Agent aktualisiert ist. Das Log sagt es; aktualisieren Sie ihn unter **Guest Agents**.

Dateien, die nur online liegen, in OneDrive oder einem anderen Cloud-Speicher ("Dateien bei Bedarf"), werden
ausgelassen: Sie zu lesen, würde sie auf den Computer herunterladen. Das Session-Log zählt sie pro Volume, mit ihrer
Größe und einigen Beispielen. Ihr Inhalt liegt bereits in der Cloud. Dateien, die auf dem Computer gehalten werden
("Immer auf diesem Gerät beibehalten"), werden wie gewohnt gesichert.

### Wie Änderungen gefunden werden {#how-changes-are-found}

- **Ganzer Computer:** Jeder Lauf liest alle belegten Daten und vergleicht sie Chunk für Chunk mit dem vorigen
  Restore-Point. Jede Änderung wird gefunden, was auch immer die Zeitstempel der Dateien sagen.
- **Ordner:** Eine Datei wird nur dann aus dem vorigen Restore-Point übernommen, wenn ihre Größe, ihre Zeiten, ihre
  Datei-ID und ihr Stempel gleich sind. Der Stempel ist ein Digest des Eintrags der Datei im Dateisystem, gelesen aus der
  Schattenkopie. Windows schreibt manche Dateien, ohne ihre Zeiten zu ändern, zum Beispiel die Registry-Hives
  `NTUSER.DAT` und `UsrClass.dat` und ihre Logs. Ihr Eintrag ändert sich trotzdem, also werden sie erneut gelesen.
  - Unter NTFS deckt der Stempel den ganzen Eintrag der Datei ab; unter ReFS ist es die Nummer der Datei im
    Änderungsjournal.
  - FAT32, exFAT und andere Dateisysteme führen keinen solchen Eintrag. Ihre Dateien werden nur nach Größe und Zeiten
    verglichen, und das Session-Log zeigt eine Warnung für das Volume.
  - Der erste Lauf eines Agenten dieser Version liest jede Datei einmal, um die Stempel zu erfassen. Ebenso ein Lauf,
    nachdem das Änderungsjournal des Volumes neu angelegt wurde. Das Session-Log sagt warum.
  - Für jedes Volume zählt das Session-Log die gelesenen Dateien und warum: neu, geändert, geändert bei gleicher Größe
    und gleichen Zeiten (mit einigen ihrer Namen) oder auf der Liste der immer gelesenen Dateien.
  - Ein älterer Agent vergleicht nur Größe und Zeiten. Aktualisieren Sie ihn unter **Guest Agents**.
- **Immer gelesen:** Manche Dateien werden bei jedem Lauf gelesen, was auch immer ihre Zeiten und Stempel sagen.
  - Die Registry-Hives, die Windows geladen hat, mit ihren Dateien `.LOG`, `.LOG1` und `.LOG2` und ihren
    Transaktionsdateien. Der Agent findet sie in der Liste der geladenen Hives des Systems; einzustellen ist nichts.
  - Die Dateien, die unter **Always read, one per line** genannt sind. Das sind Namen oder Pfadenden mit den
    Platzhaltern `*` und `?`, wie unter **Leave out**. Neue Jobs beginnen mit `*.ost`, `*.pst`, `*.sqlite` und `*.db`,
    den Dateien, die Mail-Programme und Datenbanken offen halten. Eine leere Liste liest bei jedem Lauf nur die Hives.
  - Ihr Inhalt wird trotzdem nur einmal gespeichert: Was unverändert ist, wird dedupliziert.
- **Read every file every (days):** Alle so vielen Tage (7 bei neuen Jobs) liest ein Lauf jede Datei, statt
  unveränderte zu übernehmen. Er findet, was kein Vergleich sieht, etwa Inhalt, der mit zurückgesetzten Zeiten
  geschrieben wurde. Das Session-Log sagt "every file is read (the periodic full read every 7 days, last …)". 0
  schaltet es aus. Der erste Lauf nach einem Update auf diese Version liest jede Datei einmal, da die Restore-Points
  davor ihr letztes vollständiges Lesen nicht festhalten.

### Computer, die aus sind {#computers-that-are-off}

Ein Lauf wartet eine Weile auf einen Computer, der aus ist (**Wait for a computer that is off (minutes)**); danach endet
die Aufgabe des Computers mit einer Warnung ("offline"). Mit
**Back up a computer that was off as soon as it is online, until the next run** sichert backdafuckup ihn, sobald sein
Agent wieder online ist, bis zum nächsten geplanten Lauf, höchstens so oft wie die Wiederholungen des Jobs plus einmal.
Ein solcher Lauf ist eine eigene Session, gestartet von "Catch-up". Ein Computer, der kurz vor dem Lauf ausgeschaltet
wurde, zählt ebenfalls als aus.

- **Also catch up a computer whose backup failed (a full disk, a lost connection):** Die Nachholsicherung sichert auch
  einen Computer, dessen letzter Versuch aus einem anderen Grund fehlschlug, innerhalb derselben Zahl von Versuchen.
  Standardmäßig aus: Der geplante Lauf wiederholt einen fehlgeschlagenen Computer schon (**Retries**), und ein Fehler,
  der bleibt, etwa ein voller Datenträger, schlägt erneut fehl.
- Ein mit **Stop** angehaltener Versuch wird nicht nachgeholt.

## Konsistenz {#consistency}

Der Restore-Point eines Computers ist anwendungskonsistent, wenn jeder VSS-Writer Erfolg meldet. Ein fehlgeschlagener
Writer macht ihn mit einer Warnung absturzkonsistent; das Session-Log nennt den Writer. Bei einem Ordner-Backup vermerkt
ein Writer, dessen Daten auch auf anderen Volumes liegen (zum Beispiel SQL Server), das im Log, und seine Dateien in den
gewählten Ordnern sind absturzkonsistent.

> [!WARNING]
> Ein BitLocker-Volume wird über das entsperrte Volume gelesen, seine Daten liegen also unverschlüsselt im Repository.
> Schützen Sie das Repository entsprechend.

## Einen Computer wiederherstellen {#restore-a-computer}

Öffnen Sie **Backups & Restore**, suchen Sie den Computer und wählen Sie **Restore** (siehe
[Einen Restore-Point finden](restore.md#find-a-restore-point)):
- **Files and folders:** Jedes Volume erscheint als sein Laufwerk, zum Beispiel `C:\`. Laden Sie Dateien herunter oder
  schreiben Sie sie über den Agenten des Computers auf den Computer zurück. Siehe [Dateien und Ordner](file-restore.md).
- **As a VM (XCP-ng, vSphere or Hyper-V):** eine neue VM in einem Pool, einem vCenter oder unter Hyper-V, gebaut aus der
  Hardware des Computers; der Computer selbst wird nicht angefasst. Siehe [Eine ganze VM wiederherstellen](restore-vm.md).
- **Instant recovery as a VM (vSphere, XCP-ng or Hyper-V):** Der Computer läuft als VM direkt aus dem Backup. Siehe
  [Instant Recovery](instant-recovery.md).

Ein Ordner-Backup lässt sich nur als Dateien wiederherstellen. Einen Computer als VM wiederherzustellen, braucht die
Rolle Restore operator für alles; mit der Rolle nur auf einer Objektgruppe kommen seine Dateien über
**Files and folders** zurück.

## Grenzen {#limits}

- Nur Windows.
- Dynamische Datenträger, Storage Spaces, Wechselmedien und eingehängte virtuelle Datenträger werden
  immer ausgelassen, mit einem Hinweis im Log. USB-Datenträger werden ausgelassen, sofern der Job nichts anderes sagt.
