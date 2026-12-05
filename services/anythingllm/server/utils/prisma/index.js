const { PrismaClient } = require("@prisma/client");

// npx prisma introspect
// npx prisma generate
// npx prisma migrate dev --name init -> ensures that db is in sync with schema
// npx prisma migrate reset -> resets the db

const logLevels = ["error", "info", "warn"]; // add "query" to debug query logs
const prisma = new PrismaClient({
  log: logLevels,
  // orbytide patch P-007: honour the host-provided database location. A client generated from
  // the patched schema reads DATABASE_URL on its own, but the explicit override also works
  // with a client that was generated before the patch was applied.
  ...(process.env.DATABASE_URL
    ? { datasources: { db: { url: process.env.DATABASE_URL } } }
    : {}),
});

module.exports = prisma;
