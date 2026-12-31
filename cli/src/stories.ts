import { planBuild, type Project } from "./project";
import type { Screen } from "./ui";

export const weather: Project = { name: "Weather", id: "cleme.weather", language: "csharp", output: "dll", desktop: false, features: ["widget", "settings"] };
export const sampleRoot = "C:\\Plugins\\Weather";
export type Scene = {
  screen: Screen | "Transcript";
  title: string;
  draft?: Partial<Project>;
  lines?: string[];
  buildStep?: number;
  duration?: number;
};

const creation: Scene[] = [
  { screen: "Identity", title: "Start a plugin", draft: { name: "", id: "" } },
  { screen: "Identity", title: "Name the project", draft: { name: "Wea", id: "" }, duration: 350 },
  { screen: "Identity", title: "Choose a stable ID", draft: { id: "cleme." }, duration: 600 },
  { screen: "Identity", title: "Check the folder and ID" },
  { screen: "Language", title: "Explore Go", draft: { language: "go", output: "exe" } },
  { screen: "Language", title: "Choose C#" },
  { screen: "Output", title: "Explore the bundled launcher", draft: { output: "exe" } },
  { screen: "Output", title: "Choose a managed DLL" },
  { screen: "Permissions", title: "Check desktop permissions", draft: { desktop: true, features: [] } },
  { screen: "Permissions", title: "Stay with Display access" },
  { screen: "Features", title: "Explore the optional features", draft: { features: [] } },
  { screen: "Features", title: "Add a widget", draft: { features: ["widget"] } },
  { screen: "Features", title: "Include a Settings row" },
  { screen: "Review", title: "Review the files before writing", duration: 2300 },
  { screen: "Created", title: "Initialize Git and open Weather" },
];

export const sampleBuild = planBuild({ root: sampleRoot, project: weather });
const build: Scene[] = sampleBuild.steps.map(({ title }, buildStep) => ({ screen: "Build", title, buildStep }));
build.push({ screen: "Build", title: "Development build ready", buildStep: sampleBuild.steps.length });

function sequence(stages: string[], context: string[] = []): Scene[] {
  return stages.map((title, i) => ({ screen: "Transcript", title, lines: [...context, ...stages.slice(0, i)] }));
}

export const stories = new Map<string, Scene[]>([
  ["wtf", [
    { screen: "Welcome", title: "Open an empty directory" },
    ...creation.filter(s => !s.draft),
    { screen: "Overview", title: "Open the project dashboard" },
    { screen: "Files", title: "Inspect generated files" },
    ...build,
  ]],
  ["wtf new", creation],
  ["wtf info", [{ screen: "Transcript", title: "Print project info and return to the shell" }]],
  ["wtf build", build],
  ["wtf login", sequence(["Open ClemSSO in browser", "Enter X2DFK7QP in the browser", "Approve sign-in",
    "Create security PIN  ••••••", "Confirm security PIN  ••••••", "Account ready"])],
  ["wtf certify", sequence(["Certifying @cleme", "Security PIN  ••••••", "Generating a local ML-DSA-87 key",
    "Checking the issued certificate", "Author certified"])],
  ["wtf sign", sequence(["Reading unsigned build", "Signing release with ML-DSA-87", "Writing signed plugin", "Signed offline"],
    ["cleme.weather.dll   1.2.0", "Author              @cleme"])],
  ["wtf verify", sequence(["Reading signed plugin", "Checking certificates and delegation", "Checking SHA-512 digest",
    "Valid offline · Revocation unchecked"], ["cleme.weather.dll   1.2.0"])],
  ["wtf publish", sequence(["Reading signed plugin", "Checking certificates and file digest", "Checking author key",
    "Security PIN  ••••••", "Published cleme.weather 1.2.0"], ["Release   cleme.weather 1.2.0", "Author    @cleme"])],
  ["wtf keys", sequence(["Checking author keys", "Author keys · @cleme"])],
  ["wtf revoke", sequence(["Revoking author key", "Security PIN  ••••••", "Author key revoked"])],
  ["wtf pin", sequence(["Security PIN  ••••••", "Create PIN  ••••••", "Confirm PIN  ••••••", "PIN saved"])],
  ["wtf logout", sequence(["Signing out", "Signed out"])],
  ["wtf help", [{ screen: "Transcript", title: "Print help and return to the shell" }]],
  ["wtf preview", sequence(["Choose a command with ↑↓", "Step and pause with ←→", "Press P to resume", "Switch commands to restart playback"])],
]);

export const examples = new Map([
  ["wtf certify", "wtf certify cleme"], ["wtf sign", "wtf sign --version 1.2.0"],
  ["wtf revoke", "wtf revoke $fingerprint"],
]);
