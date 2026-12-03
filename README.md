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

## GitHub Pages

Do not turn Pages on from a pull request. After this is merged:

1. Open the repo on GitHub, then Settings, then Pages.
2. Under Build and deployment, choose Deploy from a branch.
3. Choose the `main` branch and the `/ (root)` folder, then save.
4. Under Custom domain, enter `gatheringsonora.com` and save.
5. After DNS is in place, turn on Enforce HTTPS.

The file `CNAME` already contains `gatheringsonora.com`. GitHub uses that file when the site is published from the branch.

There is also a `sitemap.xml` and a `robots.txt`. The privacy page is a real page at `/privacy-policy/` so Pinterest can open it, and it is not linked from the home page, the footer, or the sitemap.

## Porkbun DNS

DNS is changed at Porkbun, separately from this repo. Do not change it from here.

For the apex domain `gatheringsonora.com`, add four A records, all with the host `@`, pointing at GitHub Pages:

- `185.199.108.153`
- `185.199.109.153`
- `185.199.110.153`
- `185.199.111.153`

For `www`, add a CNAME record pointing at `gatheringsonora-tech.github.io`.

GitHub’s own docs also list AAAA records if you want IPv6. The setup Laine asked for is the four A records plus the www CNAME.

Remove any old A or CNAME records for the same hosts that point somewhere else, or the domain will not land on this site.
