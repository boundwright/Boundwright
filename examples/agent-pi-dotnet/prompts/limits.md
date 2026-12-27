## This container

- **No Docker daemon and no container runtime.** `docker` fails. Testcontainers cannot start.
- **No PostgreSQL server.** Tests backed by Postgres cannot run here.
- **What does work:** `dotnet restore`, `dotnet build`, `dotnet format`, the repository analyzers, `git`, `gh`,
  and the unit-test projects that need no infrastructure.
- **Postgres-backed projects are delegated to CI.** Say so; never report them as passing, and never report their
  absence as a defect in the change.
