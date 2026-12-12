# ADR-0005: Shared Social.Data library and keyspace

**Status:** Accepted, with a known trade-off

## Context
Profiles, graph, posts, engagement and feeds are read together on the hottest path (feed hydration). Strict service-per-database
would turn one feed page into many synchronous service calls (posts, graph, engagement, profiles) or force large denormalised
projections per service.

## Decision
One keyspace (`instagram`) and one data-access library (`Instagram.Social.Data`) used by social-api (main writer), feed-api
(reader), fanout-worker (feed rows), media-worker (media rows) and maintenance-worker. Each repository documents its owner module
and tables; writes to a table come from one owner.

## Consequences
* Feed hydration is direct Cassandra reads with no service hops (measured server time ≈ 5 ms at 500 rps, pre-reboot).
* Schema changes are a shared contract: services deploy independently, but schema migrations must be backward compatible
  (additive columns and tables, as with `likes_by_user`). Architecture tests (`tests/Instagram.ArchitectureTests`) enforce
  project and code rules: deployables never reference each other, contracts and domain libraries have no infrastructure
  dependencies, no `ALLOW FILTERING`, no unbounded scans, and every schema table documents its query.
* The path to stricter isolation exists: split by keyspace per bounded context (graph, content, engagement, feed) behind the same
  repository interfaces when team or scale boundaries require it.
