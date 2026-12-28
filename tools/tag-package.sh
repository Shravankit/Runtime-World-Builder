#!/usr/bin/env bash
# Creates the version tag (from package.json) that the World Editor package is installed from.
# The tag holds only the package, with real files instead of Git LFS pointers: installing from a normal
# commit would download the whole project (about 4 GB) and need Git LFS.
# Use: raise "version" in package.json, commit, run this, then push the tag it prints.
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
package=Packages/com.shravankit.runtime-world-builder
tag=v$(git show "HEAD:$package/package.json" | sed -n 's/.*"version": *"\([^"]*\)".*/\1/p')
if git rev-parse -q --verify "refs/tags/$tag" >/dev/null; then echo "$tag already exists: raise the version first"; exit 1; fi

# a separate index, so that the user's own staged files are left alone
export GIT_INDEX_FILE="$(git rev-parse --absolute-git-dir)/package-index"
trap 'rm -f "$GIT_INDEX_FILE"' EXIT
git read-tree "HEAD:$package"

# swap every LFS pointer for the file it stands for
git grep -lz "^version https://git-lfs.github.com/spec" "HEAD:$package" | while IFS= read -r -d '' found; do
  file=${found#"HEAD:$package"}; file=${file#[:/]}
  blob=$(git cat-file blob "HEAD:$package/$file" | git lfs smudge | git hash-object -w --stdin)
  git update-index --cacheinfo "100644,$blob,$file"
done
if git grep -q --cached "^version https://git-lfs.github.com/spec"; then echo "some LFS files could not be read"; exit 1; fi

commit=$(git commit-tree "$(git write-tree)" -m "Runtime World Builder package $tag" -m "Built from $(git rev-parse HEAD)")
git tag -a "$tag" "$commit" -m "Runtime World Builder $tag"
echo "Created $tag. Publish it with: git push origin $tag"
