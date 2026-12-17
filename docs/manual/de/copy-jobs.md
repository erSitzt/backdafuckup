---
audience: [administrator, operator]
group: back-up
order: 30
translated-from: 959f5f550ea5
---
# Backup-Copy-Jobs

Ein [Copy-Job](glossary.md#copy-job) kopiert die Restore-Points von Backup-Jobs in ein anderes Repository: anderen
Speicher im selben Gebäude, ein Repository auf einem Backup-Proxy an einem anderen Standort oder ein S3-Repository bei
einem Anbieter im Internet. Die Kopien haben eine eigene Aufbewahrung, und jede Art von Restore funktioniert aus ihnen.

Sie brauchen die Rolle Administrator, um Copy-Jobs anzulegen, zu ändern und zu entfernen, und die Rolle Operator, um
einen zu starten. Außerdem brauchen Sie ein zweites Repository neben dem, in das die Backup-Jobs schreiben (siehe
[Repositories](repositories.md) und [S3-Repositories](s3-repositories.md)).

## Einen Copy-Job anlegen {#create-a-copy-job}

1. Öffnen Sie **Backup Jobs** und wählen Sie unter **Copy jobs** **New copy job**.
2. Geben Sie einen **Name** und, wenn Sie möchten, eine **Description** ein.
3. Wählen Sie unter **Copy the restore points of** einen oder mehrere Backup-Jobs. VMs, Computer und
   Kubernetes-Namespaces funktionieren gleich.
4. Wählen Sie unter **Into repository** das Ziel (siehe [Das Ziel-Repository](#the-target-repository)).
5. Lassen Sie **With their SQL Server log and full backups, for point-in-time restores from the copies** eingeschaltet,
   damit Restores von SQL-Server-Datenbanken auf einen Zeitpunkt auch aus den Kopien funktionieren.
6. Wählen Sie, wann er kopiert (siehe [Wann ein Copy-Job läuft](#when-a-copy-job-runs)).
7. Legen Sie fest, was er behält: **Restore points** sowie **Weekly**, **Monthly** und **Yearly** (siehe
   [Was ein Copy-Job behält](#what-a-copy-job-keeps)).
8. Lassen Sie **Enabled** eingeschaltet und wählen Sie **Save**.

### Das Ziel-Repository {#the-target-repository}

Das Ziel muss ein anderes Repository sein als die, in die die Backup-Jobs schreiben, und es muss dieselbe Blockgröße
haben: Eine Kopie behält ihre Chunks. Ein Scale-out-Repository ist in Ordnung; wählen Sie das Scale-out-Repository,
nicht einen seiner Extents. Die Kopien einer VM bleiben auf einem Extent, solange er sie aufnehmen kann.

Sobald ein Copy-Job Kopien hat, lässt sich sein Ziel nicht mehr ändern. Für ein anderes Ziel legen Sie einen neuen
Copy-Job an.

### Verschlüsselte Repositories {#encrypted-repositories}

Kopien gehen in beide Richtungen zwischen verschlüsselten und unverschlüsselten Repositories: Die Quelle entschlüsselt,
das Ziel verschlüsselt mit seinem eigenen Schlüssel. Eine Kopie aus einem
[verschlüsselten Repository](repositories.md#encryption) in eines ohne Verschlüsselung legt die Daten dort
unverschlüsselt ab; das Formular und das Session-Log warnen. Um vorhandene Backups zu verschlüsseln, kopieren Sie sie in
ein neues verschlüsseltes Repository.

## Wann ein Copy-Job läuft {#when-a-copy-job-runs}

Wählen Sie unter **When**:
- **Right after each run of a backup job (and its SQL Server backups):** Der Copy-Job startet nach jedem Lauf seiner
  Backup-Jobs, auch nach einem fehlgeschlagenen, der einige VMs gesichert haben kann, und nach SQL-Server-Backups, die
  etwas gesichert haben. Mehrere Läufe in kurzer Zeit werden zu einer Kopie.
- **On a schedule:** **Schedule** täglich oder wöchentlich, **At (HH:mm)** und bei wöchentlich die Tage.

Ein Copy-Job mit offener Arbeit, weil sein Ziel offline war oder eine Kopie fehlschlug, startet jede Stunde von selbst
erneut. Die Intervalle stehen in der [Konfigurationsreferenz](configuration.md).

**Only in a time window:** Kopien laufen nur in den Stunden von **From (HH:mm)** bis
**To (HH:mm)** an den gewählten Tagen. Ein Ende vor dem Beginn bedeutet den nächsten Tag. Außerhalb des Fensters wartet
ein Copy-Job. Am Ende des Fensters pausiert eine laufende Kopie; der nächste Beginn des Fensters setzt sie fort, ohne
erneut zu senden, was schon angekommen ist.

**Time zone** gilt für den Zeitplan, das Fenster und die wöchentlichen, monatlichen und jährlichen Kopien.

**Speed limit (MB/s)** begrenzt die Bandbreite der Session des Copy-Jobs. Es zählt die Daten so, wie sie gespeichert
sind, also komprimiert.

## Was ein Copy-Job behält {#what-a-copy-job-keeps}

Die Kopien haben eine eigene Aufbewahrung, unabhängig von der des Backup-Jobs, nach denselben Regeln wie Backup-Jobs
(siehe [Aufbewahrung](backup-jobs.md#retention)):
- **Restore points:** die neuesten Kopien jeder VM, jedes Computers oder Namespaces;
- **Weekly**, **Monthly** und **Yearly:** daneben die neueste Kopie jeder von so vielen zurückliegenden Wochen, Monaten
  und Jahren.

Nur Restore-Points, die diese Aufbewahrung behält, werden kopiert. Ein erster Lauf eines Copy-Jobs, der 7 Kopien eines
Backup-Jobs mit 30 Restore-Points behält, kopiert die neuesten 7 (und die wöchentlichen, monatlichen und jährlichen),
nicht alle 30.

Ein Restore-Point, den der Backup-Job löscht, bleibt als Kopie erhalten. Einen, der gelöscht wurde, bevor er kopiert
werden konnte, nennt das Session-Log.

Mit **With their SQL Server log and full backups, for point-in-time restores from the copies** kopiert der Copy-Job
auch die SQL-Server-Backups, die das Zeitfenster der Kopien für Restores auf einen Zeitpunkt braucht: ab der ältesten
der neuesten Kopien, dazu das Vollbackup davor. Ein Restore auf einen Zeitpunkt nimmt jedes Backup aus dem Original,
solange es besteht, sonst aus einer Kopie. Er funktioniert auch noch, nachdem der Backup-Job die Originale gelöscht hat.

## Was eine Kopie ist {#what-a-copy-is}

Eine Kopie ist ein eigener Restore-Point im Ziel-Repository, mit dem Zeitpunkt des Originals. Sie gehört zu keinem
Backup-Job: Die Aufbewahrung des Backup-Jobs, sein nächstes inkrementelles Backup und Tape-Jobs ignorieren sie. Das
Löschen einer Kopie berührt nie das Original.

**Backups & Restore** zeigt die Kopien eines Copy-Jobs als eigenen Block und jede Kopie mit dem Chip **copy**. Stellen
Sie aus einer Kopie wie aus jedem Restore-Point wieder her (siehe [Restore](restore.md)).

## Wie die Daten reisen {#how-the-data-travels}

- Nur die Chunks, die das Ziel nicht hat, werden gesendet, komprimiert, wie sie gespeichert sind, und dort geprüft, wo
  sie ankommen.
- Jede Kopie wird dort geprüft, wo ihr Repository ist (auf seinem Proxy, bei einem Repository auf einem Proxy). Eine
  Kopie, die die Prüfung nicht besteht, wird gelöscht. Ein Restore-Point, der dreimal fehlschlägt, wird mit einer Warnung
  ausgelassen.
- Der Weg wird je Paar von Repositories gewählt, und das Session-Log nennt ihn („Copies from … into … go …“):
  - Auf dem Proxy: Wenn ein Proxy beide Repositories hält, kopiert er selbst zwischen ihnen.
  - Von Proxy zu Proxy: wenn die Quelle auf einem Proxy liegt und das Ziel auf einem anderen und der Proxy der Quelle
    den Proxy des Ziels auf seinem Datenport erreicht (siehe [Voraussetzungen und Netzwerk-Ports](requirements.md)).
    Die Chunks laufen weder über den Backup-Server noch über sein Netzwerk.
  - Über den Backup-Server: in jedem anderen Fall. Ein Repository auf einem Proxy an einem anderen Standort wird über
    die eigene Verbindung dieses Proxys zum Server erreicht, sodass am entfernten Standort kein Port geöffnet werden
    muss.
- Wenn der direkte Weg zwischen zwei Proxys fehlschlägt, warnt das Log, und der Rest geht über den Backup-Server.

Was eine unterbrochene Kopie gesendet hat, nutzt noch kein Restore-Point. Das automatische Aufräumen des
Ziel-Repositorys wartet daher einige Tage, damit unterbrochene Kopien fertig werden (siehe
[Konfigurationsreferenz](configuration.md)).

## Einen Copy-Job sofort starten {#run-a-copy-job-now}

Sie brauchen die Rolle Operator.

1. Öffnen Sie **Backup Jobs**.
2. Wählen Sie unter **Copy jobs** den Play-Knopf des Copy-Jobs (**Run now**).

Die Session öffnet sich. Die Liste der Copy-Jobs zeigt, wann jeder läuft, sein letztes Ergebnis und unter **Waiting**,
wie viele Restore-Points noch zu kopieren sind und seit wann. Läufe sind Sessions der Art „Backup copy“ in **History**.

## Einen Copy-Job ändern, pausieren oder entfernen {#change-pause-or-remove-a-copy-job}

Sie brauchen die Rolle Administrator.

1. Öffnen Sie **Backup Jobs** und wählen Sie unter **Copy jobs** den Stift-Knopf des Copy-Jobs (**Edit**). Der Name
   des Copy-Jobs öffnet seinen letzten Lauf, wie bei einem Backup-Job.
2. Ändern Sie die Einstellungen, oder schalten Sie **Enabled** aus, um ihn zu pausieren.
3. Wählen Sie **Save**.

Um einen Copy-Job zu entfernen, öffnen Sie ihn, wählen **Remove** und bestätigen mit **Remove**. Ein Copy-Job, der
wartet oder läuft, lässt sich nicht entfernen; stoppen Sie zuerst seine Session. Seine Kopien bleiben: Sie werden als
Kopien eines entfernten Copy-Jobs gelistet, bis sie gelöscht werden.
