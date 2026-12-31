// Only the checkout's `bun run wtf` scripts enter here. The executable starts at main.tsx.
export {};

if (process.argv[2] === "preview" && process.argv.length === 3) {
  const { preview } = await import("./preview");
  preview();
} else {
  await import("./main");
}
