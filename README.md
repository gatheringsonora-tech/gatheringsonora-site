# Gathering Sonora

This is the front door for [Gathering Sonora](https://gatheringsonora.com/). The shop itself stays on Square at [gatheringsonora.square.site](https://gatheringsonora.square.site/). This site is plain HTML and CSS. The pages can be read with JavaScript turned off.

The home page is the shop categories, then where to find us, then contact. Header and footer links go to the existing Square pages.

## Refresh the categories

Category names, photos, and links come from Square. A small C# tool reads them from the Catalog API and rewrites the home page grid.

You need the .NET 8 SDK. The tool reads an access token from the environment. It never prints the token, and you should not put the token in a file that gets committed.

From the repo folder, on macOS or Linux:

```bash
export SQUARE_ACCESS_TOKEN="paste-the-token-here"
dotnet run --project tools/SquareCategories
```

That is a dry run. It prints the top-level categories that are visible online, and what it would change. Nothing is written.

When the list looks right:

```bash
dotnet run --project tools/SquareCategories -- --apply
```

That downloads each category image into `assets/categories/`, writes `data/categories.json`, and replaces the category grid in `index.html`. Then commit those files. Do not commit the token.

On Windows PowerShell, set the token like this instead:

```powershell
$env:SQUARE_ACCESS_TOKEN = "paste-the-token-here"
dotnet run --project tools/SquareCategories
dotnet run --project tools/SquareCategories -- --apply
```

The tool keeps categories that are top-level and have online visibility turned on. It never writes Deals or Clearance Item. Hair & Beard Care and Apothecary stay off the grid while they are hidden online. A check that does not call Square or read the token:

```bash
dotnet run --project tools/SquareCategories -- --self-test
```

The home page shows seven subcategory tiles: Body Soaps, Household Cleaning, Soap Dishes, Body Creams, Body Butters, Lip Butters, and Salves & Balms. Each photo is a live Square product from that subcategory. Homestead is in the Shop All menu, with Plants under it, because that is how Square lists it. It is not a landing-page tile. Deals and Clearance Item are not shown.

Running the tool with no arguments prints which in-stock item it would use for each tile. `--apply` downloads that photo with GET requests only and rewrites the tile block. It never adds Deals, Clearance Item, Homestead, or Local. The item id and image id for each tile are stored in `data/categories.json`.

## Hosting: Cloudflare (since Dec 7, 2026)

The site is served by Cloudflare, not GitHub Pages. Laine asked to stop hosting at GitHub on Dec 7, 2026. GitHub Pages is turned off on this repo. This repo is the code backup.

- Cloudflare account: the gatheringsonora.com zone, Free plan.
- Worker: `gatheringsonora-site`, a Worker with static assets and no git integration.
- Custom domains on that Worker: `gatheringsonora.com` and `www.gatheringsonora.com`. Cloudflare made a read-only proxied AAAA `100::` record for each.
- The Worker sends any `www` request to the same path on `https://gatheringsonora.com/` with a 301.
- SSL/TLS mode is Full (strict). Always Use HTTPS is on.

### Files that get deployed

`index.html`, `privacy-policy/index.html`, `styles.css`, `robots.txt`, `sitemap.xml`, and `assets/`. Leave out `tools/`, `data/`, `README.md`, `.gitignore`, and `.nojekyll`.

### Publishing a change

A commit to `main` here does not change the live site any more. After committing, run the C# deploy tool in `tools/CloudflareDeploy`. It uploads the site files and the www redirect Worker (`worker.js`, kept in the same folder) to the `gatheringsonora-site` Worker through the Cloudflare API.

You need the .NET 8 SDK and a Cloudflare API token with the **Workers Scripts: Edit** permission, set in the `CLOUDFLARE_API_TOKEN` environment variable. The tool never prints the token. `CLOUDFLARE_ACCOUNT_ID` is optional and defaults to the Gathering Sonora account.

From the repo folder:

```bash
dotnet run --project tools/CloudflareDeploy              # dry run (default)
dotnet run --project tools/CloudflareDeploy -- --apply    # upload and deploy
dotnet run --project tools/CloudflareDeploy -- --self-test
```

The dry run lists the site files and their Cloudflare asset hashes. If the token is set, it also asks Cloudflare which of those files are already uploaded and lists the new or changed ones that `--apply` would upload. Asking does not deploy anything. Without the token, the dry run only does the local part.

`--apply` uploads the new or changed files, creates a new Worker version with `worker.js` and all the site files, and sends 100% of traffic to it. After a deploy, check https://gatheringsonora.com/ and https://gatheringsonora.com/privacy-policy/.

The tool uses the same exclude list as the first Cloudflare deploy: it leaves out `.git`, `tools/`, `data/`, `node_modules/`, `CNAME`, `README.md`, `.gitignore`, and `.nojekyll`.

There is also a `sitemap.xml` and a `robots.txt`. The privacy page is a real page at `/privacy-policy/` so Pinterest can open it, and it is not linked from the home page, the footer, or the sitemap.

## DNS

DNS for gatheringsonora.com is managed in Cloudflare (the nameservers moved there from Porkbun on Dec 7, 2026). Do not point the apex or www at GitHub Pages again.

The old GitHub Pages records, kept here only in case someone needs to roll back:

- Four proxied A records on `gatheringsonora.com`: `185.199.108.153`, `185.199.109.153`, `185.199.110.153`, `185.199.111.153`
- A proxied CNAME on `www.gatheringsonora.com` pointing at `gatheringsonora-tech.github.io`

The mail records (Porkbun forwarding MX, SPF, the MailerLite verification TXT, the MailerLite DKIM CNAME) are separate. Leave them alone.
