# ADR-0006: RustFS instead of MinIO for local object storage

**Status:** Accepted

## Context
The local stack needs an S3-compatible store for the temp, quarantine and media buckets, plus a second endpoint for
replication and failover experiments. MinIO's community distribution changed (the community edition moved to source-only
releases and features were removed from the console), which makes it a poorer default for a reproducible local setup.

## Decision
Use RustFS (Apache-2.0, S3-compatible) in compose (`objectstore`, optional `objectstore-replica`). The application uses only the
S3 API via the AWS SDK (`IObjectStorage`), so any S3-compatible store, including AWS S3 in production, is a configuration change.

## Consequences
* Multipart upload, HEAD, prefix delete and presign work as needed (integration tests run against a RustFS container).
* **RustFS does not execute lifecycle transitions** here; storage tiering is only validated in Terraform for S3.
* RustFS is younger than MinIO; it is only the local and test store, not the production one.
