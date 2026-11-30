---
audience: [everyone]
group: back-up
order: 60
---
# Home and the status wall

**Home** is the first page of the console. It shows what needs attention, what runs now and next, and how full the
repositories are. Every user with a global role sees it, from Read-only up. A user with roles on object groups only
starts at **Backups & Restore** instead, and a SQL publisher at **SQL Server**.

## The home screen

The line under the title sums up the last 24 hours and names the next run. The page refreshes itself when a session
changes and once a minute.

![The home screen: the last 24 hours, what needs attention, today's and tonight's runs, the next jobs and the repositories' space](images/home.png)

- **Customize** chooses the layout, the density and the cards, see [Customize home](#customize-home).
- **Run a job** opens **Backup Jobs**, where operators start jobs.
- **Full screen** opens the [status wall](#the-status-wall). It is there when your layout is **Status wall**.

Most entries on the cards lead to the page where you can act. Select a session to open its log; the link at the top of
a card, such as **History** or **Manage**, opens the page behind it.

## Cards

These cards show until you choose others:

- **Key figures:**
  - **Last 24 hours:** the VMs backed up in the last 24 hours by their latest result: ok, warning, failed, running.
  - **Protected VMs:** the VMs that have a restore point, of all VMs. **show** opens **Inventory** for those without
    one.
  - **Restore point under 24 h:** the share of protected VMs whose newest restore point is younger than 24 hours, and
    the VM with the oldest one.
  - **Repository space:** how full all repositories are together, and the fullest one with its days left.
  - **Infrastructure:** how much of it is online, and what is down.
- **Needs attention:** failures and warnings, see [Needs attention](#needs-attention).
- **Running now:** the sessions that run, with their progress, how many VMs or namespaces are done and what they work on
  now; instant recoveries with the host they run on.
- **Today and tonight:** a time line from 10 hours ago to 14 hours ahead, one lane per job: what ran (done, warning,
  failed), what runs, and what is planned.
- **Next 24 hours:** backup and tape jobs, SQL Server full and system backups, log backups as one line, and rebalance
  windows of scale-out repositories. Each comes with an estimated duration: the median of the job's last five complete,
  successful runs. Maintenance runs after retention and deletes, so it has no plan of its own.
- **Repositories:** the space of each repository, its growth per week and its days left. The server records every
  repository's space once an hour. Growth compares today with a week ago, or with the oldest day while the history is
  shorter. Days left are shown while a repository grows.
- **Infrastructure:** connections, backup proxies, storage systems, tape libraries and guest agents, each with what is
  down.
- **Recent sessions:** the latest sessions with their result, duration and data.
- **Quick actions:** **Restore a VM**, **Restore files**, **Instant recovery**, **SQL database**, **New backup job** and
  **Run a job**. Each needs the role of the action it leads to.

You can add these cards:

- **Restore point age:** the VMs by the age of their newest restore point, and the oldest five.
- **Instant recoveries:** the VMs that run from a backup now, with how full their space for changes is.
- **Storage snapshots:** the storage systems and their readers.
- **Tape:** the libraries, usable tapes, requests for a cartridge, and the next tape copy.
- **SQL Server:** per server the last run, the next log backup and the next full backup.

## Needs attention

**Needs attention** lists errors first, then warnings, then notes. Each entry leads to the page where you can act. It
shows:

- VMs whose latest backup in the last 24 hours failed. **Retry** runs the job again for just that VM (Operator role);
- VMs that missed their backup, and VMs in jobs that have no restore point yet;
- repositories that are offline, or have less than 15 % free or less than 14 days left;
- connections and storage systems that cannot be reached; backup proxies, guest agents and extents that are offline;
  guest agents that wait for an update;
- readers of storage snapshots that are switched off or in verify mode;
- tape libraries with an error, requests for a cartridge, and media pools without a usable tape;
- instant recoveries whose space for changes is nearly full, or that run for more than a day;
- SQL Server log backups that are late.

When all is well, the card says **Nothing needs attention.** It shows up to 8 entries and says how many more there are;
**History** opens the list of sessions.

## Layouts

- **Overview** (the default): the cards in a grid.
- **Timeline:** the time line on top, as a plan. **Tonight** shows 18:00 to 08:00, with each job's last run drawn as a
  shadow under its next plan; **Today** shows the whole day; **Week** the backup runs of each day. Beside it:
  **Up next**, when the **Planned work ends**, and what **Needs attention**.
- **Status wall:** dark and large, for a screen. See [The status wall](#the-status-wall).
- **Compact list:** one line per card with its key figure. Select a line to open the card in place.

**Density** (**Comfortable** or **Compact**) changes the spacing between the cards.

## Customize home

1. On **Home**, select **Customize**.
2. Under **Layout**, choose **Overview**, **Timeline**, **Status wall** or **Compact list**.
3. Under **Density**, choose **Comfortable** or **Compact**.
4. Under **Cards**, check the cards you want. Move a card up or down with its arrows. The preview on the left shows the
   result.
5. Administrators choose under **Save for**: **Only me**, or **Default for everyone** (for every user who has no layout
   of their own).
6. Select **Save**.

Your layout is saved for your user and follows you to every device. **Use the default** forgets your own layout, and you
get the default again. Before you save, **Undo changes** goes back to the layout you have.

## The status wall

The status wall is for a screen in the office: dark, large, and readable from a distance without a click. It shows the
date and the time, a banner that says **All good** or what needs attention, and tiles for what runs now, what is next,
the last 24 hours, the repositories, the infrastructure, the restore points under 24 hours, and tonight's plan. It always
shows these, whatever cards you chose. It refreshes itself every 30 seconds and when a session changes.

![The status wall: a dark, large-type view of the same state for a screen in the office](images/wall.png)

To set up a screen:

1. In the screen's browser, sign in with a user that has a global role. A Read-only user is enough.
2. Open the address of the status wall, for example `https://backup01.example.com:9555/wall`. On **Home** with the
   layout **Status wall**, **Full screen** opens it too.
3. Switch the browser to full screen.

**Back to Home** in the corner leads back to the console.
