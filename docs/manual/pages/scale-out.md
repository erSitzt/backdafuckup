---
routes: [/infrastructure/repositories/{Id:guid}]
manual: scale-out#the-scale-out-page
---
# Scale-out repository

The extents of a scale-out repository, the chains on them, and where new chains go.

## Everyone
- **Extents** shows each extent's state, free space and chains; **Chains** shows on which extent each chain's new data
  goes, and why.

## Administrator
- **Add extent** adds a directory on another volume; new chains can go there at once.
- **Rebalance…** shows a plan first: which chains would move where, and each extent's free space after.
- An extent's menu (**⋮**) seals it, puts it into maintenance or evacuates it; a chain's menu moves it to another extent.
- **Settings** sets the space kept free for new chains and the window of the automatic rebalance.
