# Scoped exam record reconciliation

[Issue 225](https://github.com/philfanzhou/Emenda/issues/225) implements the pure assembly step shared by preview and commit. The [record schema](ExamRecords.md), [identity decisions](ExamRecordIdentity.md), [matching plan](ExamRecordMatcher.md) and [rule catalogue](ExamRecordRuleCatalogue.md) remain the authorities for the input, identity and checks.

## Boundary

The provider binds one authorized archive, revision, immutable base, ordered page versions and optional trusted crop registry. For an archive without verified extraction regions, supply an empty region registry. Pass the actual actor as a service-issued opaque reference. A delegated client always has the agent role. Only a trusted, scope-authorized business action can supply the teacher or service role. The provider verifies the requested revision, format and compatible rule versions before planning and repeats checks under the write lock before committing. A preview cannot reserve IDs or store an operation receipt.

`ExamRecordMerge.Apply` takes the sparse delta, trusted context and a supplied timestamp. Optional expected and current source tokens distinguish page material, annotations, grade and extraction version. A changed token produces a targeted refresh finding. The merge uses no clock, network or database. Match IDs for new positions are provisional until commit. The proposed change summary includes only local references, established IDs and submitted facts. Stable IDs newly allocated by the matcher appear in the saved record and receipt.

## Assembly

1. Validate the delta against the base. Reject replacement bodies, client authority claims, bad references, invalid types and unsafe scope changes. Normalize repeated evidence descriptors without creating fresh proof by renaming a crop.
2. Match question, subpart, position and score membership in the original scope. Keep a mounted ambiguity visible. Retire predecessor memberships from the new inventory only.
3. Merge each fact at its existing pointer before moving containers. Preserve omitted annotations, extensions, notation and evidence. A different agent or request time does not cause a new revision for identical facts.
4. Stamp new facts with the trusted actor and supplied time. A review suggestion by an agent remains unverified. A proposed agent correction is limited to an unverified response reading and must cite the exact prior field and fresh supporting evidence. It can never settle a dispute, change recorded credit, verify a reading or reopen a human decision. Any different value for a verified response is retained only as a pending observation. Original marks and official scores are independent of the review.
5. Equally ranked conflicting answers stay pending. The prior reading remains attributable in the preceding immutable revision. A scoped human confirmation of the active value or an authorized correction with new evidence can clear the service-generated dispute marker when no other response field is pending. A confirmed reference answer does not confirm the learner transcript.
6. Recompute coverage and validate the complete snapshot including score reconciliation. Reject the whole batch on a blocking finding. Persist only through the existing revision store, using its equality and request-key checks.

For an initial capture without verified crop IDs, save the observed positions first. Add available marks to those resolved boundaries through a subsequent scoped submission. Never manufacture crop identity to combine the steps. Unknown activity conditions stay absent. Reading the same material twice adds no activity.

## Verification

Run `dotnet test src/Tests/Emenda.Service.Tests -c Release --filter FullyQualifiedName~ExamRecordMergeTests` from the repository root. The synthetic tests cover replay and extension retention, two capture orders, field authority, an assisted activity fact, a blank with recorded full credit, grouped membership, scoped corrections, conflict resolution, unsupported snapshots and separate material-token drift.
