// Writes a .meta file for every asset of the package that has none. Packages installed from git are
// immutable, and Unity ignores assets without a .meta there, so the .meta files are committed. GUIDs
// are derived from the package name and the path, so regenerating never changes them.
// Folders ending in ~ (Samples~, Tests~, Tools~) and dot files are ignored by Unity and skipped here.
// Usage: node sdks/unity/Tools~/generate-meta.mjs
import { createHash } from 'node:crypto';
import { existsSync, readdirSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = dirname(dirname(fileURLToPath(import.meta.url)));
const guid = (path) => createHash('md5').update('com.pushee.sdk/' + path).digest('hex');

const footer = '  userData: \n  assetBundleName: \n  assetBundleVariant: \n';

function pluginImporter(platform) {
  const enabled = platform === 'iOS'
    ? '  - first:\n      iPhone: iOS\n    second:\n      enabled: 1\n      settings:\n        AddToEmbeddedBinaries: false\n        CPU: AnyCPU\n        CompileFlags: -fobjc-arc\n        FrameworkDependencies: UserNotifications;Security;\n'
    : '  - first:\n      Android: Android\n    second:\n      enabled: 1\n      settings: {}\n';
  return 'PluginImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  iconMap: {}\n  executionOrder: {}\n  defineConstraints: []\n'
    + '  isPreloaded: 0\n  isOverridable: 0\n  isExplicitlyReferenced: 0\n  validateReferences: 1\n  platformData:\n'
    + '  - first:\n      Any: \n    second:\n      enabled: 0\n      settings: {}\n'
    + '  - first:\n      Editor: Editor\n    second:\n      enabled: 0\n      settings:\n        DefaultValueInitialized: true\n'
    + enabled + footer;
}

function importer(path, isDir) {
  const posix = path.split(sep).join('/');
  if (isDir) {
    if (posix.endsWith('.androidlib')) return 'folderAsset: yes\n' + pluginImporter('Android');
    return 'folderAsset: yes\nDefaultImporter:\n  externalObjects: {}\n' + footer;
  }
  if (posix.startsWith('Plugins/iOS/')) return pluginImporter('iOS');
  if (posix.startsWith('Plugins/Android/Pushee/') && posix.endsWith('.java')) return pluginImporter('Android');
  if (posix.endsWith('.cs')) {
    return 'MonoImporter:\n  externalObjects: {}\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  icon: {instanceID: 0}\n' + footer;
  }
  if (posix.endsWith('.asmdef')) return 'AssemblyDefinitionImporter:\n  externalObjects: {}\n' + footer;
  if (/\.(md|json|xml|txt|properties)$/.test(posix) || !posix.includes('.')) return 'TextScriptImporter:\n  externalObjects: {}\n' + footer;
  return 'DefaultImporter:\n  externalObjects: {}\n' + footer;
}

let written = 0;
function walk(dir) {
  for (const name of readdirSync(dir)) {
    if (name.startsWith('.') || name.endsWith('~') || name.endsWith('.meta')) continue;
    const full = join(dir, name);
    const isDir = statSync(full).isDirectory();
    const rel = relative(root, full);
    // Files inside an .androidlib are part of that Android library, not separate assets.
    const insideAndroidLib = rel.split(sep).slice(0, -1).some((part) => part.endsWith('.androidlib'));
    if (!insideAndroidLib && !existsSync(full + '.meta')) {
      writeFileSync(full + '.meta', `fileFormatVersion: 2\nguid: ${guid(rel.split(sep).join('/'))}\n` + importer(rel, isDir));
      written += 1;
    }
    if (isDir && !insideAndroidLib && !name.endsWith('.androidlib')) walk(full);
  }
}

walk(root);
console.log(`${written} .meta file(s) written.`);
