# Research: 3D voxel “falling sand” with multi-resolution, gas/heat, and material strength

**Prepared:** 26 November 2026 (Pacific/Auckland)  
**For:** Jon Soren  
**Scope:** How people have actually solved subdividable voxels and falling-sand simulation, plus approaches for gas/heat flow, material strength, vacuum/zero-G, and offline replay of huge impacts. Feasibility of 3D vs a 2D fallback.  
**Method:** Focused web research. Claims below are tied to sources. Anything not independently confirmed is marked **unverified**.

---

## Executive take

A uniform-resolution 3D falling-sand world that also covers *planets, bullets, vacuum, heat, and structural steel* is not a single realtime simulation. The hard problem is **scale**: a 1024² 2D sand world is about a million cells; the same linear detail in 3D is a billion cells. Every shipped or demoed system that looks “unlimited” is actually doing one or more of: sparsity, chunked/sliding windows, render-only LOD, or offline baking.

What *is* proven:

- **2D falling sand as a game** is a solved, shippable architecture (Noita, The Powder Toy, Sandspiel).
- **3D falling sand** exists as GPU cellular automata, typically in a modest dense window (around 128³, ~2 million cells) or a sliding window over a larger stored world. It is impressive, but not planet-scale, and generally has no structural strength and only local heat/reactions.
- **Subdividable voxels** are a mature *storage and rendering* problem (octrees, OpenVDB, brickmaps, chunked LOD). Using that hierarchy as a *live multi-physics sim* (refine only where an asteroid or bullet hits) is closer to scientific AMR / VFX caching than to Minecraft or Noita.
- **Huge collisions** should be treated as an offline, deterministic bake with replay (command log + keyframes / VDB caches), not as a realtime CA tick.

**Recommendation:** Build a **2D vertical slice first** (Noita-like CA + Powder Toy-style coarse air/heat + gravity as a vector + a simple bond/strength model + deterministic recording). In parallel, or immediately after, a **small 3D GPU CA prototype** (64³ then 128³) to feel the 3D interaction and vacuum/zero-G issues. Keep the material table, chunk/brick layout, and replay format shared so a later 3D world is an upgrade, not a rewrite. Do not start with planet-scale multi-res 3D plus MPM fracture.

---

## 1. Subdividable / multi-resolution voxels

Two different problems get mixed together:

1. **Representation / rendering LOD** — store and draw a huge world cheaply, with fine voxels only where needed (or only near the camera).
2. **Simulation LOD** — actually *run physics* at multiple resolutions, refine on contact/impact, coarsen when things settle.

Almost all game engines solve (1) well. Almost none of the named games solve (2) as a general falling-sand + strength + gas sim. That matters for “asteroid hits a city” and “bullet hits a ship.”

### 1.1 Sparse voxel octrees (SVO) and SVDAGs

A sparse voxel octree stores occupied space in a tree: each node is empty, a uniform leaf, or split into eight children. Empty space and large uniform regions stay coarse. This is the classic answer to “subdividable voxels.”

- Laine and Karras, *Efficient Sparse Voxel Octrees* (2010), is the standard GPU-friendly compact SVO for ray tracing: compact child descriptors, contour data, and attachments. Good for **rendering and traversal**, not designed as a mutable multiphysics grid.  
  https://research.nvidia.com/publication/2010-02_efficient-sparse-voxel-octrees  
  Paper PDF: https://research.nvidia.com/sites/default/files/pubs/2010-02_Efficient-Sparse-Voxel/laine2010tr1_paper.pdf
- **GigaVoxels** (Crassin et al., 2009) streams fixed-size **voxel bricks** from an octree into a GPU brick pool, refining based on the view. This is view-adaptive rendering, not impact-adaptive physics.  
  http://gigavoxels.imag.fr/Publications/2009/CNLE09/CNLE09.pdf
- **SVDAGs** (sparse voxel directed acyclic graphs) merge identical subtrees, which compresses repeated structure. The 2025 paper *Aokana* uses chunked SVDAGs (256³ chunks), then aggregates eight children into coarser LOD chunks, plus camera-distance streaming, for open-world *rendering* of very large voxel maps.  
  https://dl.acm.org/doi/10.1145/3728299

**Limitation (important):** octrees and DAGs are awkward as the *only* structure for a falling-sand sim. Neighbour walks, in-place swaps, dirty-region updates, and adding extra per-voxel fields (temperature, bonds, velocity) are all cheaper on regular bricks/chunks than on deep pointer-chasing trees. John Lin makes this point explicitly: SVOs are “acceptable (not even great)” for storage and rendering, and a poor default for collision, pathfinding, dynamic objects, and extra attributes. His proposed design is modular: a common base format, specialised layouts per system.  
https://voxely.net/blog/the-perfect-voxel-engine/

### 1.2 OpenVDB, NanoVDB, and related sparse volumes

This is the VFX-industry standard for sparse, dynamic 3D grids — smoke, fire, water, level sets, point data — and the most relevant “subdividable volume” tool if huge impacts are baked offline.

- OpenVDB (Ken Museth / Academy Software Foundation) is a B-tree-like sparse 3D grid. The common configuration is a four-level tree `[root hash, 5, 4, 3]`: internal branching 32³ and 16³, **8³ leaf voxels**. Uniform regions can be stored as tiles without allocating leaves. Values live in index space; a transform maps them to world space.  
  Overview: https://www.openvdb.org/documentation/doxygen/overview.html  
  Project: https://www.openvdb.org/  
  Original paper, *VDB: High-Resolution Sparse Volumes with Dynamic Topology*: https://www.openvdb.org/documentation/
- **NanoVDB** (NVIDIA, now part of OpenVDB) is a compact, **linearised, pointer-less, read-only** snapshot of a VDB tree, designed for fast CPU↔GPU transfer, ray tracing, and collision queries. It is a great **playback / render / collide** format, not a format you mutate every tick.  
  https://developer.nvidia.com/blog/accelerating-openvdb-on-gpus-with-nanovdb/
- Related: **GVDB** (Hoetzlein, NVIDIA, 2016) was an earlier GPU VDB; NanoVDB plus later work largely superseded the “read-only on GPU” path. **NeuralVDB** compresses VDB data with hierarchical neural networks (TOG 2024) — relevant to storing baked caches, not to a live CA. **SPGrid** (Setaluri et al.) is a sparse paged grid used in some MPM/fluid research for fast access to sparse uniform tiles. **fVDB** is a later NVIDIA/research stack for large sparse volumes in ML.

**Practical use for this project:** store the world and baked impact caches as VDB; simulate in dense bricks / a sliding window; convert to NanoVDB for GPU playback and collision.

### 1.3 Brickmaps, chunked LOD, adaptive grids

These are the structures games actually ship.

- **Bricks / chunks:** fixed-size blocks (often 8³, 16³, 32³, or 64² in 2D) packed in a sparse hash or atlas. Uniform bricks store one value; empty bricks are omitted. This is cache-friendly and maps cleanly onto GPU workgroups and “sleeping” regions.
- **Gabe Rundlett / GVOX:** open voxel format and engine work that includes a **brickmap** adapter: 8×8×8 bricks, uniform bricks stored as an LOD colour, non-uniform bricks in a heap, empty bricks omitted.  
  Engine: https://github.com/GabeRundlett/gvox_engine  
  Format sources (via gvox-sys): https://docs.rs/crate/gvox-sys/latest
- **Chunked LOD (mip-style):** several parented grids, each level’s blocks twice as large (eight children in 3D). Godot Voxel’s `VoxelLodTerrain` is a clear, documented example: LOD 0 is finest; subdivision depends on viewer distance; far regions stream coarser blocks. This is **viewer LOD**, not impact refinement.  
  https://voxel-tools.readthedocs.io/en/stable/smooth_terrain/  
  https://github.com/Zylann/godot_voxel/blob/master/doc/source/api/VoxelLodTerrain.md
- **Voxel Farm** uses the same idea: LOD 0 cells of fixed size, then LOD 1…N cells of double size, eight children per parent, packed into 64-bit cell IDs. Each cell is further divided into voxels (`BLOCK_DIMENSION`).  
  https://www.voxelfarm.com/help/SpatialIndexing.html  
  Miguel Cepero’s blog (historical, including EverQuest Next-era discussion): http://procworld.blogspot.com/
- **Scientific AMR (adaptive mesh refinement):** block-structured hierarchies (AMReX, Castro, IAMR, AMROC) refine *where the physics needs it* — shocks, detonations, fluid–structure impact — and coarsen elsewhere. This is the closest existing answer to “subdivide when an asteroid hits.” It is used in computational science and some VFX, not in shipped games as a general gameplay sim.  
  AMReX: https://arxiv.org/abs/2009.12009  
  https://amrex-codes.github.io/

### 1.4 Hierarchical refinement on impact

Useful pattern, if 3D multi-scale collision is in scope:

- Keep the **canonical world** coarse (or sparse with large uniform leaves).
- On contact, **subdivide only a bounding region** around the impact (and maybe a shock/heat halo).
- Simulate the refined region at high resolution (CA, MPM, or a continuum blast solver).
- Optionally **re-aggregate** when the region quiets, or keep the crater at high res and leave the rest coarse.
- For events that are too big for realtime, run the refined solve **offline** and store the result (see §4).

This is standard in AMR and in surgical/deformable-object papers that refine an octree around a tool. It is *not* what Teardown, Space Engineers, or Noita do. Those systems pick one gameplay resolution and either cut voxels at that size or (in Noita) work in 2D pixels.

A related game-friendly cheat: **do not represent the bullet or the far-away planet at the same data structure level.** A bullet can be a particle, ray, or tiny rigid body that only *seeds* refinement or a damage stencil when it hits a coarse hull. An asteroid can be a rigid/VDB object until the frame it contacts the city volume.

### 1.5 Notable games and engines (verified, not assumed)

| Name | What it actually is | Multi-res? | Sand / fluids? | Strength / destruction? |
|---|---|---|---|---|
| **Teardown** (Tuxedo Labs / Dennis Gustafsson) | Custom C++ engine. Objects are regular-grid **voxel volumes**, modelled in MagicaVoxel, ray-marched for lighting (AO, soft shadows, specular occlusion — not full GI). Physics and graphics both use the volumes. Interviews and a GDC Plays session report voxels on the order of **10 cm**. Destruction is volume cutting plus rigid pieces; published talks emphasise SIMD, multithreading, and (for multiplayer) **deterministic destruction commands** rather than sending voxel deltas. A full per-voxel stress solve is **not** described in the public 80.lv / design interviews. | Uniform object grids, not a planetary octree. | No falling-sand CA. | Fully destructible connected voxel rigid bodies. Topology splits when cut. |
| **Space Engineers** (Keen / Marek Rosa) | Open-source-ish voxel maps. **1 m voxels**, data/geometry cells **8³**, iso-surface meshing (marching cubes style), octree storage for maps. Planets are largely procedural (seed + radius + generator); only edits need storing. Explosions **cut a sphere** out of the voxel map and spawn debris. | LOD for distant planet generation; writable detail is LOD0. | No sand CA. | Terrain/asteroid cutouts, not material yield strength. Grid blocks are a separate ship system. |
| **Astroneer** (System Era, UE4) | Custom **density/occupancy voxel terrain**, **marching cubes** to a smooth mesh, **chunked remeshing** when the terrain tool adds/subtracts density. Official blog confirms marching cubes as a core algorithm and object streaming. Deformable planets, not structural collapse. | Distance-adaptive terrain resolution is often claimed in community discussion; **not independently confirmed** from the official posts read for this note. | No falling sand. | Digging/deformation only. |
| **Dual Universe** (Novaquark) | Player-editable voxel universe. Secondary coverage of a 2020 dev blog describes a cubic voxel grid plus **HexOctree**, an in-house spherical-shell grid so planet voxels align with the surface. The original official post was not found still live on dualuniverse.game / novaquark.com at research time. | Yes, for planet geometry / LOD. | Not a CA sand sim (unverified beyond “editable voxels”). | Building/edits; not a documented material-strength sand sim. |
| **Voxel Farm** (Miguel Cepero) | Middleware / engine for procedural voxel worlds (historically associated with EverQuest Next). Chunked LOD grids as above; focus is terrain, meshing, streaming, occlusion. | Yes, chunked LOD. | No. | Editable terrain, not falling sand. |
| **Atomontage** | Commercial “microvoxel” / streamed volumetric platform (“Virtual Matter”), mesh voxelisation, LOD, editable voxel data APIs. Showcase/engine rather than a shipped falling-sand game. | Streamed LOD / progressive detail (vendor claims). | Not a documented CA sandbox. | Destructible/editable volumes are a selling point; independent technical detail is thin. |
| **John Lin** | Independent micro-voxel engine demos (e.g. 2021 “Crystal Islands”). Blog argues against a single SVO format; videos show high-detail static-ish worlds, compression, collision, fracture/mutation, path-traced GI. Not a shipped game. Some community commentary notes many shots look authored/static; treat “full dynamic fluid + fracture at island scale” as **unverified**. | Detail / compression / LOD in demos. | Fluids mentioned as future in a 2021 video description, not shown as a product. | Fracture/mutation claimed in engine feature lists. |
| **Gabe Rundlett** | GVOX format + `gvox_engine` (open). Brickmaps, Vulkan/GPU-oriented voxel experiments. Not a commercial game. | Brickmap / sparse formats. | Not a Noita-like product. | N/A |
| **Douglas Dwyer** (not “Douglas Rundlett”) | Independent voxel engine **Octo** (public archive) and later **Vortex**: ray-traced/microvoxel worlds, custom rigid-body physics, editable terrain. Separate person from Gabe Rundlett. | Engine-dependent; public technical depth is limited. | Not a documented falling-sand title. | Rigid-body voxel physics claimed. |
| **Lay of the Land** (Tooley1998, UE5, Steam app 2776090) | Custom C++ voxel engine feeding Unreal for rendering/physics/navigation. Dev logs describe a **voxel simulation** refactor (moving sand that can bury the player, parallel region updates). This is one of the few recent 3D games openly talking about **simulated sand voxels**, but it is not a Powder Toy-scale material/heat lab, and I did not verify a public engine paper. | Unverified. | Yes, at least moving sand (dev logs). | Unverified beyond typical voxel destruction/building. |

Sources for the table are listed in §6. **Euclideon / “unlimited detail”** is a cautionary example Lin also cites: impressive rendering claims, weak evidence of a general-purpose writable sim.

**Gap:** none of these shipped games combine Noita-style per-cell CA, Powder Toy-style air/heat, Teardown-style destruction, and VDB-style multi-resolution in one system. That combination is the research project.

---

## 2. Falling-sand simulations

### 2.1 The 2D genre, in brief

A falling-sand sim is a **cellular automaton on a grid of materials**. Each cell is a material (or empty) plus a little state. Simple local rules — “if the cell below is empty, fall”; “if blocked, try diagonally”; “liquids also slide sideways”; “gases invert gravity”; “if density(below) is lower, swap” — produce piles, flow, buoyancy, fire, and surprising interactions.

This is *not* Navier–Stokes and not a particle method, though some games hybridise (Noita’s splash particles, Powder Toy’s coarse air field, Sandspiel’s GPU wind).

### 2.2 Noita — “Falling Everything”

Primary sources: Petri Purho’s GDC talk *Exploring the Tech and Design of Noita*, the 80.lv interview, and Nolla’s engine page.

- Talk (YouTube): https://www.youtube.com/watch?v=prXuyMCgbTc  
- 80.lv interview: https://80.lv/articles/noita-a-game-based-on-falling-sand-simulation  
- Engine page (links the talk): https://nollagames.com/fallingeverything/  
- GDC Vault listing: search “Exploring the Tech and Design of Noita”  
- Game Developer writeup: https://www.gamedeveloper.com/design/video-understanding-the-remarkable-tech-and-design-of-i-noita-i-

**Simulation.** Custom “Falling Everything” engine. Almost all of the behaviour is classic falling sand:

- Sand: try down, else down-left / down-right.
- Liquids: same, plus left/right. Different densities are swaps, not a fluid solver.
- Gases: invert the liquid rules (try up first).
- Fire: pick a random neighbour; ignite if flammable; water may become steam.
- Static solids usually do nothing until an explosion flags them as “collapse candidates,” which then become sand or are carved into rigid bodies.

**Rigid bodies.** Pixels that belong to a body store a body id and UV/local coordinate. Shapes are extracted with **marching squares**, then simulated with **Box2D**. If pixels are destroyed or a body is cut, the shape is rebuilt (and may become multiple bodies). An earlier experiment (Bloody Zombies, 2008) already used a hybrid: pull pixels out of the CA into a ballistic particle sim, then put them back when they hit the world — still used in Noita for splashes.

**Scaling / threading (the important bit).** Updating a CA bottom-up is hostile to multithreading (order matters; pixels cross chunk borders). Noita’s solution, described by Purho:

1. World is split into **64×64 chunks**.
2. Each chunk tracks a **dirty rectangle** of cells that still need updates — settled regions cost almost nothing.
3. A naive thread-per-chunk would race when a pixel walks into a neighbour. Locks/atomics were considered too expensive.
4. Instead they update in **four checkerboard-like rounds**. In a given round, selected chunks may move pixels only inside the chunk **plus a 32-pixel halo** in each cardinal direction. Halos don’t overlap other live chunks in that round, so no locks.

This is the reference architecture for a large, mostly-static, CPU-side sand world.

**Limits.** 2D only. Gravity is “down.” Gases and heat are rule-based, not a conservation-law fluid. Material *strength* is mostly “static until we decide it collapses or becomes a rigid body,” not a stress field in steel vs plastic. World size is large because most of it is asleep.

### 2.3 The Powder Toy — heat, pressure, air

Source of truth: the open-source tree.

- Repo: https://github.com/The-Powder-Toy/The-Powder-Toy  
- Config (current master): `CELL = 4`, air grid `CELLS = (153, 96)`, particle/world resolution `RES = CELLS * CELL` = **612×384** (235,008 cells).  
  https://github.com/The-Powder-Toy/The-Powder-Toy/blob/master/src/SimulationConfig.h  
- Air solver: `src/simulation/Air.cpp`

**Architecture.** Two layers:

1. A **particle / cell material grid** at full resolution (the sand sim, with many elements, reactions, temperature on particles).
2. A **coarse Eulerian air grid**, one cell per 4×4 particles, storing pressure `pv`, velocity `vx, vy`, and ambient heat `hv`.

Each frame, velocity is updated from pressure gradients and pressure from velocity divergence; fields are smoothed and advected; walls block flow. Ambient heat can diffuse and be carried by air velocity, giving a cheap convection effect. Constants in `SimulationConfig.h` (`AIR_TSTEPP`, `AIR_VADV`, `AIR_VLOSS`, `AIR_PLOSS`, …) show this is a **stable, heavily damped, visually tuned** solver, not a strict compressible Navier–Stokes code.

“Vacuum” in Powder Toy is essentially **low or negative pressure** on that air grid, not a true absence of medium with free-molecular flow and radiative cooling.

**Limits.** Small fixed world (one screen). CPU. 2D. Gravity is mostly downward, with optional Newtonian gravity on a related coarse map. This is the best *game* reference for coupling a sand CA to heat and pressure.

### 2.4 Sandspiel

Max Bittker, 2018–2019. Rust/Wasm CA on a dense 2D grid (species + a few state bytes), uploaded each frame as a WebGL texture. A **GPU Navier–Stokes-style wind/fluid** field (classic GPU Gems stable-fluids style) exchanges data with the Wasm material sim.

- Post: https://maxbittker.com/making-sandspiel/  
- Source: https://github.com/maxbittker/sandspiel

Relevant idea: **keep the material CA simple, and put continuous fluid on a separate field** (as Powder Toy does on CPU). Sandspiel’s fluid is for wind and pretty motion, not vacuum-correct gas.

### 2.5 3D falling-sand attempts and their limits

These exist. They are real. They also show the ceiling.

**Powder Toy 3D** (codyhxyz) — the most complete public 3D attempt found.

- https://github.com/codyhxyz/Powder-Toy-3D  
- Playable: https://tpt3d.codyh.xyz  

GPU-native WebGPU sim + raymarching. Default active volume is a **128³** grid (~2.1 million cells); the README claims on the order of **240 sim steps/s** in that regime (hardware-dependent; not re-benchmarked here). Movement is a **3D Margolus block CA**: the grid is partitioned into non-overlapping 2×2×2 blocks whose phase shifts each step; each block is solved once so **mass is conserved** and two particles cannot race for the same cell (the usual GPU sand bug). Velocity, density displacement, toppling, liquid splash, and buoyant/Brownian gases are packed into those block solves, plus a local reaction pass.

A “world” mode stores a much larger map (**1024×128×1024** in the README) but only **simulates a 128³ window** that slides as the camera/player moves; edits outside the window are compressed and reloaded later. Settled **4×4×4 bricks sleep** if they and their neighbours are quiet.

That sliding-window + sleeping-brick design is the most practical 3D lesson: you never simulate the whole planet.

**3DCellularWorld** (Unity) and the report *A Framework of Artificial Matter* (Christian G. Hahm, Temple University, 2023). Conservative 3D partitioned CA (again Margolus-style 2×2×2), CPU mesh or GPU ray-march, explicit vacuum-as-empty-space framing, conservation of matter.  
- https://github.com/ccrock4t/3DCellularWorld  
- https://cis.temple.edu/tagit/publications/TAGIT-TR-18.pdf

**Voxel Sand** (WebGPU Margolus CA in the browser): https://voxelsim.neocities.org/

**Other 2D GPU work** useful for algorithm ideas, not for 3D scale:

- DeckardGer/Powder-Sim — 512², many Margolus passes on WebGPU. https://github.com/DeckardGer/Powder-Sim
- codyhxyz/granular — Metal/GPU 2D, propose/commit for deterministic mass conservation, optional coarse 4:1 pressure field, claims 2048²–4096² sustained and bit-identical determinism (author-benchmarked, not re-run here). https://github.com/codyhxyz/granular

**Shared limits of 3D CA sand:**

- Active cells stay in the low millions for comfortable realtime on a GPU, unless rules are tiny and sleeping is aggressive.
- Neighbourhood logic in 3D is nastier (26-neighbours, more topple directions, gases finding “ceilings”).
- Order and conflicts are harder; **Margolus / propose-commit** is the current best practice on GPU.
- Heat, pressure, and strength are still mostly missing or very local.
- A sliding window does not, by itself, let a bullet-sized object interact correctly with a planet-sized object.

### 2.6 Margolus vs scanline CA (why GPU sand looks different)

Classic CPU sand (Noita, early Powder Toy style) scans cells in a chosen order and **scatters** moves. That is simple and looks good, but it is racy on a GPU.

**Margolus** (block CA, Norman Margolus, 1980s): partition into non-overlapping 2×2 (or 2×2×2) blocks, update each block as a closed permutation, then shift the partition. Benefits: trivial parallelism, exact mass conservation, no two-writers-one-cell. Costs: more passes, some visual grid artifacts unless phases are staggered carefully, and “velocity” has to be encoded as a cell property rather than a free ballistic move of many cells per tick.

**Propose/commit** (used in granular): every cell proposes a destination; a deterministic total order picks one winner per destination. Also conservation-friendly and GPU-friendly.

For a 3D prototype, start with one of these two, not a naively ported Noita scan.

---

## 3. Gas, heat, and material strength

### 3.1 Families of approach

| Approach | Idea | Good for | Weak for | Notes |
|---|---|---|---|---|
| **Cellular automata** (Noita, TPT, PT3D) | Local discrete rules on a grid | Fun matter, fire, simple gases, cheap large asleep worlds | Accurate gas dynamics, shocks, strength, vacuum physics | Best gameplay prototype path |
| **Eulerian grid fluid** (Powder Toy air, Sandspiel wind, stable fluids, compressible Euler) | Fields of velocity/pressure/temperature on a grid | Heat diffusion, pressure waves, smoke, convection when gravity exists | Vacuum (low-density breakdown), very large domains unless sparse/AMR | Use a **coarser** grid than the material CA |
| **SPH** (smoothed particle hydrodynamics) | Particles carry mass, density from neighbours | Splashes, free surfaces, gas expanding into empty space | Neighbour search cost, tensile instability, mixing with a voxel world | Natural for “plume into vacuum,” weaker for huge calm worlds |
| **MPM** (material point method) | Particles carry constitutive state, transfer to a background grid and back | Snow, sand, dough, *fracture emerging from plasticity*, two-way rigid coupling | Cost, complexity, memory; not a whole-planet representation | Best *offline* or local high-res solid/granular solver |
| **Peridynamics** | Each point interacts with a horizon of neighbours via bonds; break bonds to fracture | Cracks in solids, heterogeneous materials | Expensive; research-heavy | Close cousin of bonded-particle / lattice methods |
| **Bonded voxels / lattice springs / DEM** | Voxels or particles connected by breakable springs/beams | Game-friendly steel vs plastic vs concrete; ships, buildings | Needs careful solver; can be jittery | Closest *gameplay* match to “material strength” |
| **FEM-lite / co-rotational FEM** | Mesh elements, stress/strain, delete or split elements | Engineering accuracy, offline impact | Meshing, robustness, cost; bad fit to a sand CA | Leave for offline or later |

### 3.2 MPM, the snow paper, and Taichi

The graphics-standard reference is MLS-MPM:

- Hu, Fang, Ge, Qu, Zhu, Pradhana, Jiang, *A Moving Least Squares Material Point Method with Displacement Discontinuity and Two-Way Rigid Body Coupling*, SIGGRAPH 2018 (ACM TOG).  
  https://dl.acm.org/doi/10.1145/3197517.3201293
- Implementation / tutorial code: https://github.com/yuanming-hu/taichi_mpm  
- Course notes: http://mpm.graphics (hosted course PDF: https://yuanming.taichi.graphics/publication/2019-mpm-tutorial/mpm-course-2019.pdf)
- Houdini ships an **MPM Solver** SOP with a deterministic particle-to-grid option, and VDB colliders — useful as a reference for *offline* big impacts, not as a game runtime.  
  https://www.sidefx.com/docs/houdini20.5/nodes/sop/mpmsolver.html

MPM particles store a deformation gradient. A fixed-corotated snow model with aggressive tensile stretch clamping is enough to make material **tear into chunks**. That is gold for asteroid-into-city *offline*, and overkill as the base loop of a falling-sand game.

### 3.3 Bonds, peridynamics, and “steel vs plastic”

For *gameplay* strength (a steel hull holds, plastic shears, a weld fails, a ship breaks into rigid pieces), the usual pattern is:

1. Voxels (or a coarser lattice of nodes) are **connected to neighbours**.
2. Each bond has stiffness, max strain/stress, maybe fatigue, maybe temperature softening.
3. Forces are integrated (or a relaxation/constraint solver is used).
4. When a bond exceeds its limit, it **breaks**.
5. **Connected-component** analysis turns isolated regions into new rigid bodies (this step is exactly what Smash Hit / Teardown-style destruction already does after a cut).

Gustafsson’s 2014 *Cracking destruction* post (Smash Hit, pre-Teardown) is honest about the game tradeoff: real objects break at the weakest point after stress builds; he instead **breaks around the impact**, caps contact impulses, re-solves, and then checks topology. That feels good and is much cheaper than FEM.  
https://blog.voxagon.se/2014/05/13/cracking-destruction.html

Peridynamics (Silling and later graphics papers, e.g. peri-fracture work at SCA 2014) is the continuum version of “break bonds in a horizon.” LAMMPS documents bond-based peri models. Worth stealing *ideas* from, not necessarily a full peri solver, for a first prototype.

Teardown itself, in public interviews, is “connected voxel rigid bodies + cutting,” not a published yield-stress simulation of steel. That is enough for chaotic destruction; it is **not** enough if the design goal is “this aluminium spar buckles, this steel one does not, under the same load.” If that distinction matters, budget a bond/lattice layer — and accept that it will only run on a modest number of active solids, not every sand grain.

### 3.4 Heat

Three mechanisms, and they are not interchangeable:

1. **Conduction** — heat flows through matter. Easy on a CA or a coarse grid (neighbour average / discrete Laplace). Materials get a conductivity. Vacuum **does not conduct**.
2. **Convection / advection** — heat is carried by moving gas or liquid. Requires a velocity field and a medium. **Dies in zero-G** as buoyancy-driven flow (hot air does not rise if there is no gravity). Forced flow (fans, vents, expanding gas) still works.
3. **Radiation** — Stefan–Boltzmann emission and absorption. This is the dominant heat path in vacuum (sunlit hull vs night hull, radiator panels). Almost no falling-sand game models it. For a space game it should at least be a simplified surface term on solids exposed to empty cells.

Powder Toy and Noita mostly do (1) and a cartoon of (2). A space/planet project needs (1) + a little (3) + advection only where gas exists.

Phase changes (melt, boil, freeze, burn) can stay CA-style: temperature thresholds plus energy cost, as in Powder Toy.

### 3.5 Gas flow, vacuum, and low / zero G

This is the requirement that most sand games get wrong if you just “add a Z axis.”

- **Noita/TPT gases “rise” because gravity exists.** In zero-G, a gas puff must **expand isotropically** (plus any momentum), not crawl along a ceiling toward “up.”
- **Gravity must be a field or a vector**, not a hard-coded +Y. On a planet, it points to a centre (or a local down). In space, it is ~0, or a weak N-body/central field. Powder Toy already has a coarse gravity map and a Newtonian option — steal that idea.
- **Vacuum is not “air with pressure = 0” in the Powder Toy sense**, though that is a decent *cartoon* if you also treat empty cells as “no medium.” Continuum grid fluids (Euler / Navier–Stokes) become invalid when density is so low that the **Knudsen number** is large (mean free path comparable to the feature size). Then the right physics is free-molecular flow / DSMC, which you do **not** want as a game runtime. Practical game model:
  - Empty cell = vacuum (no conduction, no background pressure to push against).
  - A gas cell (or a clump of them) expands into adjacent empty cells, conserving mass and internal energy, until it is so thin you **delete** it or convert it to a cheap particle/tracer.
  - Pressure forces only exist where gas cells touch solids or other gas.
- **SPH or particles** handle a jet venting into vacuum more naturally than a dense Eulerian grid, because particles can just fly into empty space. A hybrid is reasonable: CA/grid in pressurised interiors, particles for venting plumes.
- **Do not fill the universe with an air grid.** Air/heat fields should be **sparse** and exist only where gas or a heated solid actually is (VDB/brick of atmosphere around a ship or over a planet).

### 3.6 A sensible layering for this project

Think in layers that can be turned on independently:

1. **Material CA / Margolus sand** (solids, powders, liquids, simple gases) on bricks, with sleeping.
2. **Coarse, sparse Eulerian air + heat** (4× or 8× coarser) overlapping only regions that have gas or large temperature gradients. Powder Toy’s split is the right instinct.
3. **Gravity / body-force field** sampled per brick or per coarse cell.
4. **Bond lattice on “structural” materials only** (steel, aluminium, plastic, welded assemblies), not on loose sand. On failure, drop to rigid shards or to sand.
5. **Radiation term** on solid–vacuum faces (can be extremely approximate at first).
6. **Offline MPM / compressible blast / AMR** for city-killing impacts, imported back as caches.

---

## 4. Offline big impacts and replay

Realtime is the wrong goal for “asteroid vs city.” Replay is the right one.

### 4.1 Deterministic simulation

If the sim is **deterministic** (fixed timestep, integer or well-defined float mode, no unordered threading, seeded RNG), then a replay can be:

- the **initial state** plus a **log of inputs / events** (spawn asteroid at t, player cuts here, seed = X), re-simulated on demand; or
- that log plus **keyframes** so you can scrub without re-simulating from t = 0.

This is also how Teardown multiplayer avoids sending voxel data: the server sends **destruction commands**, clients apply them in the same order. Join-in-progress requires replaying the command buffer; they had to cap it.  
https://80.lv/articles/teardown-developer-breaks-down-multiplayer-and-voxel-destruction-tech

GPU CA can be deterministic if updates are pure functions and conflict resolution has a total order (Margolus or propose/commit). Author claims in granular emphasise bit-identical results; treat that as a design goal, and test it, don’t assume.

**Caution:** raw IEEE floats plus parallel reductions are not automatically deterministic across GPUs/vendors. For replay that must match exactly, prefer integer state, fixed-point, or “same GPU, same binary” plus frequent keyframes.

### 4.2 Recording deltas and keyframes

Practical game approach:

- Tick at a fixed `dt`.
- Record a compact **command stream** (all non-sim inputs and scripted events).
- Every N ticks, or after a major topology change, write a **keyframe**: sparse bricks / VDB of materials, velocities, temperatures, rigid-body poses, RNG state.
- Between keyframes, store **dirty-brick deltas** (only bricks that changed). Sleeping bricks make this cheap.
- Playback = load nearest keyframe, optionally re-sim forward, or interpolate renders if you also cached display meshes/volumes.

For cinematic playback of a baked impact, you may not re-sim at all — just play cached volumes.

### 4.3 Baking to VDB / NanoVDB caches

This is how VFX already plays back huge fluid and destruction sims:

- Run the expensive solver (Houdini MPM, FEM, AMR blast, or a high-res offline build of your own sim) once.
- Write per-frame **.vdb** (level set of solids, density/temperature/velocity of gas, maybe point clouds of debris).
- Playback uses NanoVDB on the GPU for ray marching and collisions, or converts a window back into gameplay voxels when the player “enters” the ruined city.

Houdini’s simulation caching (`.sim` / file cache / VDB collider workflows) is the production template.  
https://www.sidefx.com/docs/houdini/dyno/cache

For this project, a home-grown equivalent is: **offline high-res brick dump → OpenVDB → NanoVDB playback**, plus a tool that **stamps the final frame back** into the coarse gameplay world (crater, debris field, atmosphere loss).

---

## 5. Feasibility, budgets, and a first prototype

### 5.1 Cell counts (order-of-magnitude)

These are planning numbers, not benchmarks run for this memo.

| Setup | Cells | What history suggests |
|---|---|---|
| Powder Toy 2D | 612×384 ≈ **2.4×10⁵** | Comfortable CPU, rich elements + air/heat |
| 2D “one HD screen” | ~1920×1080 ≈ **2×10⁶** | CPU possible with dirty rects (Noita class); easy on GPU |
| 2D large GPU sand | 2048²–4096² ≈ **4×10⁶–1.7×10⁷** | Claimed by GPU-native 2D projects; simple material sets |
| 3D 64³ | **2.6×10⁵** | Easy GPU / even CPU prototype |
| 3D 128³ | **2.1×10⁶** | Current “full window” sweet spot (Powder Toy 3D) |
| 3D 256³ | **1.7×10⁷** | Possible with simple rules + sleeping; heavy with rich heat/strength |
| 3D 512³ | **1.3×10⁸** | Generally not a full realtime rich CA; sparse/offline |
| 3D 1024³ | **1.1×10⁹** | Storage/render-only, or a tiny refined region inside a coarse world |

Rule of thumb: **budget a few million *active* cells** for a rich realtime sim on a current GPU, and much less on CPU if rules are Branchy. Worlds can be much larger if 99% of bricks are asleep or stored coarse.

### 5.2 3D vs 2D

**2D is the reliable product path.** Noita proves a deep game can be made from these systems. Multi-resolution is also simpler (quadtrees, 64² chunks). Gas, heat, vacuum, and zero-G can all be prototyped correctly in 2D (side view for planets/ships, or a “cutaway ship in space” toy). Huge impacts can be baked and replayed in 2D first.

**3D is feasible and “pretty nifty” in a bounded volume**, especially on the GPU, and is the right long-term look for ships, asteroids, and rooms in vacuum. It is **not** feasible as “the whole planet is live 1 cm voxels.” The moment you want a bullet and a city and a planet, you are in multi-res + offline-bake territory, even if the local gameplay is 3D.

**Suggested decision:** do not choose 3D *or* 2D as a religious split. Choose **2D as the systems laboratory**, with a **3D GPU slice** to test whether the same rules are fun in volume. Only after both feel good, invest in hierarchical worlds and baked impacts.

### 5.3 Suggested starting architecture

Shared concepts from day one (even if the first binary is 2D):

- **Bricks/chunks** as the unit of storage, sleep, dirty tracking, and I/O. 64² in 2D (Noita); 8³ or 16³ in 3D (VDB/GVOX-like).
- A **material table**, not hard-coded `if (sand)`: density, phase, friction/topple, conductivity, heat capacity, flammability, strength/bond parameters, whether it is “structural.”
- **Gravity as a vector field**.
- **Empty = vacuum** (no background air). Gas is a material (or a coarse field) that expands; heat radiates from exposed solids later.
- **Fixed timestep**, seeded RNG, a **command log**.
- Render can be dumb at first (blit 2D, ray-march or mesh 3D).

**Prototype path (phased):**

1. **2D CA playground** (a week-scale slice): sand, liquid, gas, wall, vacuum; dirty rects or sleeping chunks; gravity toggle (down / off / toward a point). Success = a sealed “spaceship” that vents when you poke a hole, and a pile of sand on a planet surface.
2. **Coarse air/heat overlay** (Powder Toy style): temperature, conduction, a cheap pressure field *only where gas exists*. Success = convection on a planet, no convection in zero-G, heat soaks through a hull.
3. **Structural bonds + components** on a subset of cells: beams of “steel” vs “plastic,” break on strain, then Box2D (2D) or a simple rigid solver. Success = a small station snaps under a projectile, a thicker steel wall does not.
4. **Deterministic record/replay** of that scene (inputs + keyframes). Success = scrub an impact twice and get the same cracks.
5. **3D GPU Margolus toy** in 64³–128³ with the same material table and vacuum/gravity rules. Success = a 3D room vents, a sand pile forms, performance stays interactive.
6. **Only then:** sparse brick world + sliding sim window; refine-on-impact for a local high-res region; offline bake of a “city killer” to VDB and play it back.

What to deliberately defer: full MPM in the main loop, a custom FEM, planet-sized live air, network lockstep, and photoreal rendering.

### 5.4 Risks worth naming early

- **Scale envy.** Demos of billions of voxels are usually render-only or static. Designing as if the sim can do that will stall the project.
- **One structure for everything.** Use bricks for the sim, VDB for caches, maybe an octree only for queries/LOD. Lin is right about this.
- **Gravity hard-coded as down.** This one design choice blocks the space/planet requirement; fix it in prototype 1.
- **Strength on every grain of sand.** Bonds belong on manufactured solids. Loose powder should stay CA.
- **Realtime city-killer.** Don’t. Bake and replay.
- **3D too early.** The systems work (heat, vacuum, bonds, replay) is dimension-agnostic and faster to debug in 2D.

---

## 6. Sources

### Most useful (start here)

1. Petri Purho, *Exploring the Tech and Design of Noita* (GDC talk, YouTube) — https://www.youtube.com/watch?v=prXuyMCgbTc
2. Petri Purho / Nolla, 80.lv interview (rules, dirty 64×64 chunks, four-round checkerboard, marching squares + Box2D) — https://80.lv/articles/noita-a-game-based-on-falling-sand-simulation
3. The Powder Toy, `SimulationConfig.h` + `Air.cpp` (612×384 world, 4×4 air/heat/pressure grid) — https://github.com/The-Powder-Toy/The-Powder-Toy
4. codyhxyz, Powder Toy 3D (GPU 128³ Margolus CA, sleeping bricks, sliding world window) — https://github.com/codyhxyz/Powder-Toy-3D
5. Ken Museth / ASWF, OpenVDB overview — https://www.openvdb.org/documentation/doxygen/overview.html
6. Braithwaite & Museth, *Accelerating OpenVDB on GPUs with NanoVDB* — https://developer.nvidia.com/blog/accelerating-openvdb-on-gpus-with-nanovdb/
7. Hu et al., MLS-MPM (SIGGRAPH 2018) and Taichi implementation — https://dl.acm.org/doi/10.1145/3197517.3201293 — https://github.com/yuanming-hu/taichi_mpm
8. Dennis Gustafsson, 80.lv interview on Teardown voxels, determinism, multiplayer command replay — https://80.lv/articles/teardown-developer-breaks-down-multiplayer-and-voxel-destruction-tech

### Subdividable voxels, engines, games

- Laine & Karras, *Efficient Sparse Voxel Octrees* (2010) — https://research.nvidia.com/publication/2010-02_efficient-sparse-voxel-octrees
- Crassin et al., *GigaVoxels* (2009) — http://gigavoxels.imag.fr/Publications/2009/CNLE09/CNLE09.pdf
- Wang et al., *Aokana: A GPU-Driven Voxel Rendering Framework for Open World Games* (PACMCGIT 2025) — https://dl.acm.org/doi/10.1145/3728299
- John Lin, *The Perfect Voxel Engine* — https://voxely.net/blog/the-perfect-voxel-engine/
- John Lin, Crystal Islands engine reveal (video description, feature claims) — https://www.youtube.com/watch?v=8ptH79R53c0
- Godot Voxel, smooth terrain LOD — https://voxel-tools.readthedocs.io/en/stable/smooth_terrain/
- Voxel Farm, Spatial Indexing — https://www.voxelfarm.com/help/SpatialIndexing.html
- Miguel Cepero, Procedural World blog — http://procworld.blogspot.com/
- Gabe Rundlett, gvox_engine — https://github.com/GabeRundlett/gvox_engine
- Douglas Dwyer, Octo (archived public engine) — https://github.com/DouglasDwyer/octo-release  
  Patreon (Vortex; not independently audited) — https://www.patreon.com/cw/DouglasDwyer
- Atomontage — https://www.atomontage.com/  (older snapshot: https://archive.atomontage.com/)
- Space Engineers, voxel constants (1 m voxels, 8³ cells) — https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage/Voxels/MyVoxelConstants.cs
- Space Engineers, explosion voxel cutout — https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/ParticleEffects/MyExplosion.cs
- Marek Rosa, super-large worlds / procedural asteroids (2014) — https://blog.marekrosa.org/2014/12/space-engineers-super-large-worlds_17.html
- Astroneer, “Going Faster” (marching cubes, streaming) — https://blog.astroneer.space/p/going-faster/
- Unreal, Astroneer development interview — https://www.unrealengine.com/developer-interviews/inspired-space-inside-the-development-of-astroneer
- Dual Universe HexOctree (secondary coverage; official post not found live) — https://massivelyop.com/2020/02/28/dual-universe-shares-the-tech-being-used-to-optimize-performance-going-forward/  
  https://www.mmorpg.com/news/dual-universe-dev-blog-looks-at-tech-optimization-2000117365
- Lay of the Land (Steam) — https://store.steampowered.com/app/2776090/Lay_of_the_Land/  
  Dev log on voxel sand sim — https://www.gamesinprogress.com/indie-game-developers/tooley1998/simulating-thousands-of-voxels-in-my-voxel-game
- Software Engineering Daily, *Teardown and Voxel-Based Rendering with Dennis Gustafsson* (2025; voxel size discussed in the interview/transcript) — https://softwareengineeringdaily.com/podcasts/teardown-and-voxel-based-rendering-with-dennis-gustafsson/
- Gustafsson, *Combining bombastic heists…* (Teardown design, custom C++ engine, MagicaVoxel) — https://www.gamedeveloper.com/design/combining-bombastic-heists-with-a-fully-destructible-voxel-world-in-i-teardown-i-
- AMReX paper — https://arxiv.org/abs/2009.12009

### Falling sand and 3D CA

- Nolla, Falling Everything — https://nollagames.com/fallingeverything/
- Short GDC notes — https://braindump.jethro.dev/posts/gdc_vault_exploring_the_tech_and_design_of_noita/
- Max Bittker, *Making Sandspiel* — https://maxbittker.com/making-sandspiel/
- Hahm, *A Framework of Artificial Matter* (2023) — https://cis.temple.edu/tagit/publications/TAGIT-TR-18.pdf
- 3DCellularWorld — https://github.com/ccrock4t/3DCellularWorld
- Voxel Sand (WebGPU) — https://voxelsim.neocities.org/
- codyhxyz/granular — https://github.com/codyhxyz/granular
- Margolus, “Physics-like models of computation,” *Physica D*, 1984 (block CA; cited via Hahm and standard CA literature)

### Strength, heat, fluids, caches

- Gustafsson, *Cracking destruction* (Smash Hit procedural breakage) — https://blog.voxagon.se/2014/05/13/cracking-destruction.html
- Taichi MPM explained source — https://github.com/yuanming-hu/taichi_mpm/blob/master/mls-mpm88-explained.cpp
- Houdini MPM Solver — https://www.sidefx.com/docs/houdini20.5/nodes/sop/mpmsolver.html
- Houdini, caching simulations — https://www.sidefx.com/docs/houdini/dyno/cache
- GPU Gems, *Fast Fluid Dynamics Simulation on the GPU* (stable fluids; also cited by Bittker) — commonly at https://developer.nvidia.com/gpugems/gpugems/part-vi-beyond-triangles/chapter-38-fast-fluid-dynamics-simulation-gpu
- LAMMPS, peridynamics howto — https://docs.lammps.org/Howto_peri.html
- Review of voxelisation data structures (VDB, NanoVDB, SPGrid mentions) — https://www.mdpi.com/1424-8220/21/24/8241

### Unverified or weakly verified items

- Exact Teardown voxel size of 10 cm comes from interviews (Software Engineering Daily / GDC Plays coverage), not from a shipped engine header I inspected.
- Whether Teardown later added a prototype stress/integrity solver is **not confirmed** here; public design interviews still describe cutting connected voxel volumes, not a yield-stress solve.
- Astroneer using an octree for terrain LOD is widely repeated; the official posts confirmed marching cubes + chunked remeshing + streaming, not the octree claim.
- Dual Universe HexOctree details are from press summaries of a 2020 dev blog; the original official URL was not retrieved live.
- John Lin engine internals (DAG vs other formats, how dynamic fracture really is) are only partly documented; the blog is clear on design philosophy, the videos are demos.
- Performance numbers quoted from project READMEs (PT3D ~240 steps/s, granular 2048²–4096²) were not re-benchmarked.
- Atomontage’s deeper runtime architecture is mostly vendor material.
- Lay of the Land’s exact sim algorithm (CA vs particles vs Unreal physics) was not documented in a technical paper I found.

---

## 7. Bottom line for the first week of building

If the goal is to *explore* the hard requirements, not to render a planet at millimetre scale:

- Steal **Noita’s** dirty chunks and (if CPU) checkerboard scheduling.
- Steal **Powder Toy’s** coarse air/heat field, but make air **sparse** and **gravity a vector**.
- Steal **Teardown’s** “volumes + cut + connected components + command-log replay,” and add bonds only where material strength matters.
- Steal **OpenVDB/NanoVDB** as the cache format for anything too big to tick live.
- Use **3D Margolus CA in a 128³ window** as the proof that 3D sand is fun — not as the planet.

That is a project that can start this week in 2D, prove vacuum and heat, and still leave a door open to a nifty 3D world.
