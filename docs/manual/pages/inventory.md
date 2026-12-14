---
routes: [/inventory]
manual: inventory#the-vm-list
---
# Inventory

The VMs, hosts, storage and networks of the pools, vCenters and Hyper-V hosts and clusters, and whether each VM has a
backup.

## Everyone
- **Without backup** shows the VMs that no job backs up and that have no restore point.
- **Newest backup** shows the age of each VM's newest restore point; select it to open the VM in **Backups & Restore**.
- **CBT** shows whether changed block tracking is on for the VM.
- **Search by name, host or guest OS** narrows every pool. The tabs **Storage**, **Networks** and **Hosts** show the
  rest of each pool.
