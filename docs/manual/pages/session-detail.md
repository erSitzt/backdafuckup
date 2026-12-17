---
routes: [/sessions/{Id:guid}]
manual: history#read-a-session
---
# Session

One session with its figures, throughput, data path, objects and log.

## Everyone
- **Log** says what happened, line by line. A failed object shows its error under **Objects**.
- **Data path** shows the way the data took: switch between **Collapsed**, **Stages** and **Networks**. The bottleneck
  is named at the top.
- **Throughput** draws the rates over the run time; **As a table** lists them.
- In **Disks**, a full read is marked `*`; hover over it for the reason.
- A run of a job shows **Run n of m**: the arrows open the run before and after it, and **Edit job** (**Job settings**)
  opens the job.

## SQL publisher
- **Unpublish** removes a database you published; changes made to it are discarded.

## Restore operator
- **Stop** ends a running restore, file restore or instant recovery.

## Operator
- **Stop** ends a running backup, copy or tape job.
