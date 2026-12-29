# OctoGhast migration plan

This is a consumer migration plan. Keep the existing save and protocol versions until
byte fixtures, rejection cases and schema fingerprints establish whether they can be reused.

1. **Freeze fixtures first.** Capture each assembly's current name, saved flag, field order,
   whole payload, individual field bytes and network schema. Include empty markers, prototype
   overrides, missing components, invalid data and unsaved network components. Keep paired
   saves and network frames for replay tests.
2. **Generate registrations alongside the existing ones.** Make implicit names explicit,
   preserving any removed Component suffix. Number marked primary constructor parameters first,
   then marked declared members in the old generator's order. Use property targets for records.
   Translate unsaved markers to the registration flag. Each module exposes its local
   `Generated.Components.Create()`. Keep module selection and composition in the host.
   Compare both registries by exact type and ordinal name. Replace the old assembly attribute,
   manifest interface, registry indexes and saved serializer generator after parity.
3. **Move game values into codecs.** Use the reader and writer context for the current world
   and content table. Preserve Guid.TryWriteBytes ordering for entity IDs, the empty ID rule,
   three decimal coordinates, Int32 definition indexes in first-use order and nonnegative
   Int64 milliseconds. Keep validation and resolution in the game. Adapt existing custom value
   methods explicitly, including any nullable or array framing around those values.
   Inventory shared structs defined outside each component assembly, including nested uses.
   Export shared value serializers from their defining assembly or use explicit field codecs.
   Implement `IEntityReferenceContext` on the operation context to translate handles.
   Keep automatic structural inference local. Shared enums retain their built-in encoding.
   Audit existing codec IDs across modules. Reuse one implementation and declared type per ID.
   Compare bytes against fixtures and assign a new ID when the representation changes.
   Check fingerprints even when a codec reproduces the old bytes.
4. **Adapt world persistence.** Warm both active and waiting pools. In
   `CataclysmWorldEntitiesSaveUnitCodec`, keep the name table, identity, length bounds,
   whole/removed/fields tags and comparison against the prototype basis. Iterate `Saved`,
   call Has and Write, and use Fields.Length and WriteField for differences.
   In `WorldEntities`, resolve names through TryGet. Pass each bounded slice to Read or
   ReadField and require exact consumption on scratch entities. Keep prototype completion,
   identity checks, parent links, paused-time handling and publication in the game.
   Keep the scratch entity alive through decoding. If a decoder releases it and returns,
   restore throws `InvalidOperationException`. Discard the stale reference and account for
   callback side effects before retrying. Never destroy a recycled occupant as cleanup.
   Reject unexpected duplicate whole components before Read because it can replace.
   Remove uses the typed store. A first field patch adds the decoded struct directly.
   Existing patches raise replacement events and maintain ordering. Check observers and
   declared access where the old code assigned through Ref.
5. **Keep replication separate.** Index audience, network-only members, removal and state
   projections by registered type. Derive the numbered list from All in ordinal name order,
   retaining the UInt16 limit. Keep network generation where projections differ from saved
   members. Reuse positional I/O only where field encodings agree. Retain visibility, ownership,
   session state, acknowledgements, baselines, receiver validation and negotiation.
6. **Gate cutover on compatibility.** Compare old and new writer bytes and cross-read both ways.
   Replay prototype differences and verify equivalent state and events. Compare the protocol
   digest across builds before retiring the generic reader, writer and serializer wrappers.
   Retain legacy shape formatting or deliberately change the game versions and reject older data.

## Compatibility checks

The common numeric, valid Boolean, int-backed enum, UTF-8 string, nullable and immutable
array encodings match by design. Default immutable arrays still become empty. The new reader
rejects noncanonical Boolean and string prefixes and malformed UTF-8. The old string limit
counted UTF-16 units after decoding. Keep that validation in an adapter in addition to a byte
bound. Old array limits applied separately to each array. Choose a payload-wide budget and
retain per-array checks in codecs if exact refusal behavior matters. Verify excluded-member
initializers because generated whole reads start at the CLR default.

The new schema string **changes the fingerprint** if substituted directly.
For legacy peers preserve the old `name|savedSchema|audience:stateSchema` text for networked
components, including old type spellings, comma-separated name/type pairs and the unsaved token.
Keep the ordinal sort and FNV-1a calculation over each UTF-8 schema plus LF in
`ProtocolSchema.Version`. Include the same message, action and map schemas.
The new nested wire descriptors omit CLR identity and cannot reconstruct every old spelling.
Keep the old strings in an application adapter or version the protocol explicitly.
