// seed-bootstrap.mjs — one-shot initialisation for the OrbytideUI-hosted AnythingLLM.
//
// Runs `prisma migrate deploy` (idempotent), applies the default seed, then creates or
// recovers a single internal API key and prints it as the LAST line of stdout:
//
//   {"apiKey":"<key>"}
//
// The host reads exactly this envelope and never logs it. The key is generated with the same
// uuid-apikey helper the upstream API uses, so it already matches what validApiKey expects.
//
// This script must not print the key anywhere else, and must not write any secrets to disk
// beyond the api_keys row that validApiKey already reads.

import { execFileSync } from "node:child_process";
import { createRequire } from "node:module";
import { fileURLToPath } from "node:url";
import path from "node:path";

const require = createRequire(import.meta.url);
const serverRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const prismaCli = path.join(serverRoot, "node_modules", "prisma", "build", "index.js");
const schema = path.join(serverRoot, "prisma", "schema.prisma");

// The schema reads the database location from DATABASE_URL (orbytide patch P-007), and the
// host points it at an absolute path inside the user data root. The install tree is never
// written to, so the app also works from a read-only installation directory.
if (!process.env.DATABASE_URL) {
  console.error("bootstrap failed: DATABASE_URL is not set");
  process.exit(1);
}

function migrate() {
  execFileSync(process.execPath, [prismaCli, "migrate", "deploy", "--schema", schema], {
    cwd: serverRoot,
    env: { ...process.env },
    stdio: ["ignore", "inherit", "inherit"],
  });
}

async function seedAndKey() {
  // Import the upstream ApiKey model so the secret format matches exactly.
  const { ApiKey } = require(path.join(serverRoot, "models", "apiKeys.js"));

  // Apply the default seed (system settings) exactly like `prisma db seed` does.
  const { PrismaClient } = require("@prisma/client");
  const prisma = new PrismaClient();
  try {
    const settings = [
      { label: "multi_user_mode", value: "false" },
      { label: "logo_filename", value: "anything-llm.png" },
    ];
    for (const setting of settings) {
      const existing = await prisma.system_settings.findUnique({ where: { label: setting.label } });
      if (!existing) await prisma.system_settings.create({ data: setting });
    }
  } finally {
    await prisma.$disconnect();
  }

  // Recover the host's internal key if it already exists, else create it once.
  const existing = await ApiKey.get({ name: "OrbytideUI internal" });
  if (existing && existing.secret) {
    process.stdout.write(JSON.stringify({ apiKey: existing.secret }) + "\n");
    return;
  }

  const created = await ApiKey.create(null, "OrbytideUI internal");
  if (created.apiKey?.secret) {
    process.stdout.write(JSON.stringify({ apiKey: created.apiKey.secret }) + "\n");
    return;
  }

  throw new Error(created.error || "API key creation returned no secret");
}

try {
  migrate();
  await seedAndKey();
} catch (error) {
  console.error("bootstrap failed:", error?.message || error);
  process.exit(1);
}
