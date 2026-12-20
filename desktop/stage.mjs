import { cpSync, existsSync, rmSync } from "node:fs";

const web = new URL("../web/dist/", import.meta.url);
const viewer = new URL("../viewer/dist/", import.meta.url);
const destination = new URL("./dist/", import.meta.url);

for (const input of [new URL("index.html", web), new URL("index.html", viewer), new URL("cmaps/", viewer)]) {
  if (!existsSync(input)) throw new Error(`Missing desktop frontend input: ${input.pathname}`);
}
rmSync(destination, { recursive: true, force: true });
cpSync(web, destination, { recursive: true });
cpSync(viewer, new URL("_viewer/pdf/", destination), { recursive: true });
