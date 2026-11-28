# Matter manufacturer clusters (MEI)

A Matter device may carry clusters, attributes and commands that no version of the specification
defines. They are the vendor's own, and they are where a device's advertised feature set stops
matching what the product actually does. The ecosystem app offers effects, zones, valve position or
person tracking, and the Matter surface offers on/off and a level.

This page describes what those elements are, what the controller can do with them, and how to decide whether
reaching one is worth the work. Matter in both directions is described in
[Matter controller](matter-controller.md) and [Matter bridge](matter-bridge.md).

## The identifier shape

A manufacturer element carries its owner in the top 16 bits. The cluster id is the vendor id shifted
left by 16, or-ed with a suffix in `0xFC00`–`0xFFFE`; the ids of its own attributes and commands are
that same vendor prefix or-ed with a small ordinal.

| Element | Example | Reads as |
|---|---|---|
| Cluster | `0x130AFC01` | vendor `0x130A`, cluster `0xFC01` |
| Attribute of that cluster | `0x130A0018` | vendor `0x130A`, attribute `0x0018` |
| Command of that cluster | `0x130A0000` | vendor `0x130A`, command `0x0000` |

Two consequences follow.

The vendor prefix on a cluster is not necessarily the device's own vendor id. A device implements whatever its
platform brought with it, so a sensor from one brand routinely carries a silicon or platform vendor's cluster, and
a thermostat carries an ecosystem vendor's marker cluster. Read the owner off the top 16 bits of the cluster id.
`BasicInformation.VendorID` answers a different question.

Do not filter attribute lists by magnitude. The global attributes (`FeatureMap`, `AttributeList`,
`AcceptedCommandList` and so on) sit at `0xFFF8`–`0xFFFD`, and manufacturer attributes are larger still, so
dropping everything large also drops every manufacturer attribute. Filter on the global range itself.

## What the controller side can do

Reading and invoking are very different amounts of work. The controller adapter is part of
[reeve-iot/reeve-plugin-matter](https://github.com/reeve-iot/reeve-plugin-matter).

| Operation | State |
|---|---|
| Read a manufacturer attribute | Works generically. The adapter's cluster read takes numeric cluster and attribute ids, and a value whose element the data model does not know passes through unreshaped. A manufacturer cluster needs only to reach the probe list. |
| Subscribe to one | Works the same way: the wildcard subscription already carries whatever the node reports. |
| Invoke a manufacturer command | Refused. The invoke path resolves the command's TLV schema from the data model first and raises an unmodelled-element error when there is none. There is no raw-payload escape hatch. |

Mapping a vendor attribute means adding it to the probe list, a canonical slot and a capability descriptor.
Invoking a vendor command needs the cluster to be defined first for the underlying Matter library, as a TLV schema
plus a model entry, or a raw-TLV path with its own encoding contract in the adapter.

## Deciding whether to reach one

Manufacturer elements are opaque. Matter gives no self-description beyond the id lists: no names, no types, no
payload schemas. A cluster advertising thirteen commands tells you there are thirteen of them and nothing else.

Work through the cheap options first, in this order.

1. Port-scan the device on the LAN. The vendor's own local API is often still listening and often
   documented, and it describes itself far better than a reverse-engineered cluster. A JSON-RPC control port that
   answers a property read, together with a discovery response that lists the methods this unit implements, can
   settle the question in minutes and leads to an ordinary plugin against a published protocol.
2. Check whether the cluster is already documented. Some ecosystem vendors' clusters are defined and
   implemented in the open by other controller projects, attribute by attribute. Others are only catalogued by id
   and device count with no semantics. A named attribute is a day's work, and an id with a count is a research
   project.
3. Read the attributes you already can. Values alone often identify the cluster's purpose, such as a version
   triple, a platform product key or a marker boolean, and cost one entry in a probe list.
4. Only then consider commands. A command-only cluster with undocumented payloads can be reached only by
   observing the vendor's own controller talking to the device.

A documented local API is a better target than an undocumented cluster, because the plugin model has a place
for the former and the Matter model has none for the latter.

## Shapes seen in the wild

These patterns recur.

| Shape | What it is |
|---|---|
| One attribute holding a URL, no commands | A pointer to the vendor's app. Inert; nothing to read, nothing to send |
| A single boolean attribute owned by an ecosystem vendor | An ecosystem marker, not a feature |
| Three attributes reading as a version triple | Firmware or build metadata for the vendor's own updater |
| Symmetric command sets — the same ids accepted *and* generated | A bidirectional tunnel, usually the vendor's non-Matter datapoint protocol carried over Matter. The richest and the least documented. |
| Named attributes with no commands | Energy, valve position, sensitivity. Readable today |

A device may also place its manufacturer clusters on an endpoint whose device type is itself
vendor-defined and absent from the data model. That endpoint yields no canonical device and should
not be expected to.
