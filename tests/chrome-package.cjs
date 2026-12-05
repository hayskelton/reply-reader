const fs = require('node:fs/promises');
const path = require('node:path');

async function copyChromePackage(source, destination) {
    const manifestBytes = await fs.readFile(path.join(source, 'manifest.json'));
    const manifest = JSON.parse(manifestBytes);
    const assets = new Set([manifest.background.service_worker]);
    for (const group of manifest.content_scripts) {
        for (const name of [...(group.js || []), ...(group.css || [])]) assets.add(name);
    }
    // Read the whole package before replacing any files in an upgrade fixture.
    const files = await Promise.all([...assets].map(async name => {
        if (/[:\\]/.test(name) || name.split('/').some(part => !part || part === '.' || part === '..'))
            throw Error('Invalid Chrome extension path: ' + name);
        return [name, await fs.readFile(path.join(source, name))];
    }));
    files.push(['manifest.json', manifestBytes]);
    for (const [name, bytes] of files) {
        const file = path.join(destination, name);
        await fs.mkdir(path.dirname(file), {recursive:true});
        await fs.writeFile(file, bytes);
    }
    return manifest;
}

module.exports = {copyChromePackage};
