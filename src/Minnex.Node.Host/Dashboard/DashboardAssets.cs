namespace Minnex.Node.Host.Dashboard;

/// <summary>
/// Self-contained, Electron-free HTML, CSS, JavaScript, and official Minnex mark SVG for the local
/// <c>minnex-node open</c> browser dashboard using the shared Minnex suite theme (Direction A:
/// Suite Rail &amp; App-First Shelf). Makes zero external network requests and uses zero inline
/// scripts or inline style attributes so strict self-only Content-Security-Policy holds.
/// </summary>
internal static class DashboardAssets
{
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public const string MarkSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" width="512" height="512" viewBox="0 0 512 512">
          <rect width="512" height="512" rx="116" fill="#f7f2e4"/>
          <rect x="6" y="6" width="500" height="500" rx="112" fill="none" stroke="#2a2118" stroke-opacity=".14" stroke-width="2"/>
          <g transform="translate(88 88) scale(14)">
            <circle cx="5" cy="19.5" r="0.28" fill="#2a2118"/>
            <path d="M5 19.5 V7.2 C5 5.4 6.2 4.6 7.4 6 L13.6 14 C14.6 15.5 14.05 17 12 17 C9.95 17 9.4 15.5 10.4 14 L16.6 6 C17.8 4.6 19 5.4 19 7.2 V16" fill="none" stroke="#2a2118" stroke-width="0.5" stroke-linecap="round" stroke-linejoin="round"/>
            <circle cx="19" cy="18.155" r="1.155" fill="#95421d"/>
          </g>
        </svg>
        """;

    public const string IndexHtml = """
        <!DOCTYPE html>
        <html lang="en" data-theme="light">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>minnex &bull; node</title>
          <link rel="icon" type="image/svg+xml" href="/minnex-mark.svg" />
          <link rel="stylesheet" href="/dashboard.css" />
        </head>
        <body>
          <a class="skip-link" href="#main-content">Skip to main content</a>

          <div class="suite-shell">
            <!-- Left vertical-stem navigation rail -->
            <aside class="suite-rail" aria-label="Minnex Node navigation">
              <div class="rail-brand">
                <img class="brand-mark" src="/minnex-mark.svg" width="32" height="32" alt="Minnex mark" />
                <span class="rail-wordmark">
                  <span class="wordmark-main">minnex</span>
                  <span class="wordmark-dot" aria-hidden="true">&bull;</span>
                  <span class="wordmark-app">node</span>
                </span>
              </div>

              <nav class="rail-nav" aria-label="Dashboard sections">
                <a class="rail-item is-active" href="#overview" data-nav="overview" aria-current="page">Overview</a>
                <a class="rail-item" href="#packs" data-nav="packs">Models &amp; Packs</a>
                <a class="rail-item" href="#computers" data-nav="computers">Computers</a>
                <a class="rail-item" href="#pair" data-nav="pair">Network &amp; Pairing</a>
                <a class="rail-item" href="#engines" data-nav="engines">Engines</a>
              </nav>

              <div class="rail-footer">
                <div class="rail-status-card">
                  <div class="rail-status-head">
                    <span id="status-badge" class="state-pill state-ready">Ready</span>
                    <span id="node-version" class="version-pill">v0.9.0</span>
                  </div>
                  <div id="rail-computer-name" class="rail-computer-name">Loading Node&hellip;</div>
                  <div id="rail-status-sub" class="rail-status-sub">Local runtime idle</div>
                </div>
                <div class="theme-group" role="group" aria-label="Color theme">
                  <button type="button" class="theme-btn is-active" data-set-theme="light" aria-pressed="true">Light</button>
                  <button type="button" class="theme-btn" data-set-theme="dark" aria-pressed="false">Dark</button>
                  <button type="button" class="theme-btn" data-set-theme="auto" aria-pressed="false">Auto</button>
                </div>
              </div>
            </aside>

            <div class="suite-workspace">
              <div id="toast-region" class="toast-region" role="status" aria-live="polite" hidden></div>

              <main id="main-content" class="workspace-inner">
                <!-- Section 1: Overview -->
                <section id="overview" class="suite-section" aria-labelledby="overview-heading">
                  <header class="page-head">
                    <div>
                      <p class="eyebrow">Local Runtime</p>
                      <h1 id="overview-heading" class="page-title">Overview</h1>
                      <div class="computer-row">
                        <span id="computer-name-label" class="computer-label">Loading Node&hellip;</span>
                        <button type="button" id="rename-open-btn" class="link-btn">Rename</button>
                      </div>
                    </div>
                    <div class="btn-row">
                      <button type="button" id="refresh-now-btn" class="btn btn-secondary">Refresh</button>
                    </div>
                  </header>

                  <form id="rename-form" class="card inline-panel" hidden>
                    <label class="field-label" for="computer-name-input">Computer name</label>
                    <div class="inline-row">
                      <input id="computer-name-input" class="input" type="text" maxlength="120" required placeholder="Studio Workstation" />
                      <button type="submit" class="btn btn-primary">Save name</button>
                      <button type="button" id="rename-cancel-btn" class="btn btn-ghost">Cancel</button>
                    </div>
                  </form>

                  <!-- 3-column hardware readout -->
                  <div class="hw-grid" aria-label="Hardware specifications">
                    <div class="card hw-card">
                      <span class="hw-label">Processor</span>
                      <strong id="hw-cpu" class="hw-value">Detecting&hellip;</strong>
                      <span id="hw-cores" class="hw-sub">Logical cores</span>
                    </div>
                    <div class="card hw-card">
                      <span class="hw-label">Graphics</span>
                      <strong id="hw-gpu" class="hw-value">Detecting&hellip;</strong>
                      <span id="hw-vram" class="hw-sub">Shared or system memory</span>
                    </div>
                    <div class="card hw-card">
                      <span class="hw-label">Memory</span>
                      <strong id="hw-memory" class="hw-value">Detecting&hellip;</strong>
                      <span id="hw-memory-sub" class="hw-sub">System RAM available</span>
                    </div>
                  </div>
                  <p id="hw-cpu-note" class="hw-cpu-note" hidden>Running on CPU. All local models work here; connecting another computer with a GPU speeds up large imports and AI indexing (faces, visual search, and text).</p>

                  <div class="overview-split">
                    <div class="card">
                      <div class="card-head">
                        <div>
                          <h2 class="card-title">Connected Minnex apps</h2>
                          <p class="muted">Local apps registered to run models through this Node.</p>
                        </div>
                        <span id="connected-apps-count" class="meta-pill">0 connected</span>
                      </div>
                      <div id="connected-apps-list" class="app-chips-list"></div>
                    </div>

                    <div class="card">
                      <div class="card-head">
                        <div>
                          <h2 class="card-title">Activity &amp; Pause</h2>
                          <p id="pause-summary" class="muted">AI jobs run normally.</p>
                        </div>
                        <div class="throughput-badge">
                          <strong id="hw-throughput">0.0 items/s</strong>
                          <span id="hw-queue" class="muted-inline">Queue idle</span>
                        </div>
                      </div>
                      <div class="btn-row">
                        <button type="button" id="pause-1h-btn" class="btn btn-secondary">Pause 1 hour</button>
                        <button type="button" id="pause-indef-btn" class="btn btn-secondary">Until resumed</button>
                        <button type="button" id="resume-btn" class="btn btn-primary" hidden>Resume</button>
                      </div>
                    </div>
                  </div>

                  <div class="card switches-card">
                    <div class="switches-list">
                      <label class="switch-row" for="sw-remote-compute">
                        <span class="switch-copy">
                          <span class="switch-title">Allow paired computers to run AI jobs here</span>
                          <span class="switch-hint">Share local GPU and CPU batches with authorized paired computers.</span>
                        </span>
                        <input id="sw-remote-compute" class="switch-input" type="checkbox" role="switch" />
                      </label>

                      <label class="switch-row" for="sw-autostart">
                        <span class="switch-copy">
                          <span class="switch-title">Start Minnex Node automatically when you sign in</span>
                          <span class="switch-hint">Keep local models and packs ready after sign-in without administrator elevation.</span>
                        </span>
                        <input id="sw-autostart" class="switch-input" type="checkbox" role="switch" />
                      </label>

                      <label class="switch-row" for="sw-tray">
                        <span class="switch-copy">
                          <span class="switch-title">Show Minnex Node in system tray or menu bar</span>
                          <span id="tray-hint" class="switch-hint">Quick menu for status, pairing, and pause controls.</span>
                        </span>
                        <input id="sw-tray" class="switch-input" type="checkbox" role="switch" />
                      </label>
                    </div>
                  </div>
                </section>

                <!-- Section 2: Models & Packs (Two-Axis App-First + Category Filtering) -->
                <section id="packs" class="suite-section" aria-labelledby="packs-heading">
                  <header class="page-head">
                    <div>
                      <p class="eyebrow">App-First Shelf</p>
                      <h2 id="packs-heading" class="page-title">Models &amp; Packs</h2>
                      <p class="page-sub">Browse offline AI models, maps, books, and reference data grouped by the Minnex apps you use.</p>
                    </div>
                    <span id="packs-summary-pill" class="meta-pill">0 installed</span>
                  </header>

                  <div class="card location-card">
                    <div class="location-head">
                      <div class="location-copy">
                        <span class="field-label">Pack storage folder</span>
                        <code id="pack-location-path" class="location-code">Loading&hellip;</code>
                        <p id="pack-location-warning" class="warning-text" hidden></p>
                      </div>
                      <button type="button" id="move-packs-open-btn" class="btn btn-secondary">Move&hellip;</button>
                    </div>

                    <form id="move-packs-form" class="inline-row top-gap" hidden>
                      <label class="sr-only" for="move-packs-input">New pack storage folder path</label>
                      <input id="move-packs-input" class="input" type="text" required placeholder="Enter absolute destination folder path" />
                      <button type="submit" class="btn btn-primary">Move folder</button>
                      <button type="button" id="move-packs-cancel-btn" class="btn btn-ghost">Cancel</button>
                    </form>
                  </div>

                  <div id="prune-banner" class="card prune-banner" hidden>
                    <span id="prune-banner-text" class="prune-copy"></span>
                    <button type="button" id="prune-open-btn" class="btn btn-secondary btn-sm">Clean up&hellip;</button>
                  </div>

                  <!-- Primary Axis: Per-App Scope Tabs -->
                  <div class="filter-bar">
                    <div id="pack-app-tabs" class="segmented-tabs" role="tablist" aria-label="Filter packs by Minnex app"></div>
                  </div>

                  <!-- Optional uninstalled-app quick filter (shown only inside All apps) -->
                  <div id="pack-other-app-bar" class="other-app-filter-bar" hidden>
                    <span class="other-app-filter-label">Other apps:</span>
                    <div id="pack-other-app-pills" class="category-pills" role="group" aria-label="Filter by non-installed Minnex app"></div>
                  </div>

                  <!-- Secondary Axis: Dynamic Category Pills, Status, Sort & Search -->
                  <div class="filter-bar filter-bar-secondary">
                    <div id="pack-category-pills" class="category-pills" role="group" aria-label="Filter packs by type"></div>
                    <div class="filter-controls">
                      <label class="sr-only" for="pack-status-select">Status filter</label>
                      <select id="pack-status-select" class="select-pill">
                        <option value="all">All statuses</option>
                        <option value="installed">Installed</option>
                        <option value="installing">Installing</option>
                        <option value="needs-acceptance">Needs license</option>
                        <option value="available">Available</option>
                      </select>
                      <label class="sr-only" for="pack-sort-select">Sort packs</label>
                      <select id="pack-sort-select" class="select-pill">
                        <option value="category">Group by category</option>
                        <option value="size-desc">Largest first</option>
                        <option value="size-asc">Smallest first</option>
                        <option value="name-asc">Name (A&ndash;Z)</option>
                      </select>
                      <label class="sr-only" for="pack-search-input">Search models and packs</label>
                      <input id="pack-search-input" class="search-pill" type="search" placeholder="Search packs, publishers, licenses&hellip;" />
                    </div>
                  </div>

                  <!-- Active filter summary & quick reset -->
                  <div id="pack-results-bar" class="pack-results-bar" hidden>
                    <span id="pack-filter-summary" class="pack-results-summary"></span>
                    <div class="pack-results-actions">
                      <button type="button" id="pack-toggle-groups-btn" class="btn btn-ghost btn-sm" hidden>Collapse all</button>
                      <button type="button" id="pack-reset-filters-btn" class="btn btn-secondary btn-sm" hidden>Reset filters</button>
                    </div>
                  </div>

                  <div id="packs-groups" class="packs-groups"></div>

                  <!-- Quiet collapsed shelf for non-installed Minnex apps -->
                  <details id="other-apps-shelf" class="other-apps-shelf" hidden>
                    <summary class="other-apps-summary">
                      <div class="other-apps-copy">
                        <span class="other-apps-title">Other Minnex apps (not installed on this computer)</span>
                        <span id="other-apps-meta" class="muted-inline">Optional packs for apps you haven&rsquo;t installed yet.</span>
                      </div>
                      <span id="other-apps-toggle-label" class="btn btn-ghost btn-sm">Show optional packs</span>
                    </summary>
                    <div id="other-apps-groups" class="packs-groups other-apps-body"></div>
                  </details>
                </section>

                <!-- Section 3: Computers -->
                <section id="computers" class="suite-section" aria-labelledby="computers-heading">
                  <header class="page-head">
                    <div>
                      <p class="eyebrow">Compute Pool</p>
                      <h2 id="computers-heading" class="page-title">Computers</h2>
                      <p class="page-sub">Share batch analysis across this computer and paired Minnex Nodes on your network.</p>
                    </div>
                    <button type="button" id="pair-peer-open-btn" class="btn btn-primary">Add computer&hellip;</button>
                  </header>

                  <form id="pair-peer-form" class="card inline-panel" hidden>
                    <h3 class="panel-heading">Pair another compute computer</h3>
                    <div class="form-grid">
                      <div>
                        <label class="field-label" for="peer-url-input">Remote Node HTTPS URL or pairing link</label>
                        <input id="peer-url-input" class="input" type="url" required placeholder="https://node.example:28443" />
                      </div>
                      <div>
                        <label class="field-label" for="peer-code-input">8-character pairing code</label>
                        <input id="peer-code-input" class="input mono-input" type="text" maxlength="12" placeholder="ABCD-EFGH" />
                      </div>
                      <div>
                        <label class="field-label" for="peer-name-input">Optional display name</label>
                        <input id="peer-name-input" class="input" type="text" maxlength="120" placeholder="Desk GPU Node" />
                      </div>
                    </div>
                    <div class="btn-row top-gap">
                      <button type="submit" class="btn btn-primary">Connect &amp; pair computer</button>
                      <button type="button" id="pair-peer-cancel-btn" class="btn btn-ghost">Cancel</button>
                    </div>
                  </form>

                  <div id="pool-nodes-list" class="stack-list"></div>
                </section>

                <!-- Section 4: Network & Pairing (LAN-First) -->
                <section id="pair" class="suite-section" aria-labelledby="pair-heading">
                  <header class="page-head">
                    <div>
                      <p class="eyebrow">Encrypted Gateway</p>
                      <h2 id="pair-heading" class="page-title">Network &amp; Pairing</h2>
                      <p class="page-sub">Connect another computer or phone over your home network (LAN) with TLS 1.3 encryption.</p>
                    </div>
                    <span id="tls-mode-pill" class="meta-pill">TLS 1.3</span>
                  </header>

                  <div class="card switches-card">
                    <div class="switches-list">
                      <label class="switch-row" for="sw-network-enabled">
                        <span class="switch-copy">
                          <span class="switch-title">Allow other devices on your network</span>
                          <span class="switch-hint">Open the TLS 1.3 HTTPS listener for paired apps and compute Nodes.</span>
                        </span>
                        <input id="sw-network-enabled" class="switch-input" type="checkbox" role="switch" />
                      </label>
                    </div>
                  </div>

                  <!-- Single pairing card defaulting to Home network (LAN) with opt-in Tailscale switcher -->
                  <div class="card pairing-card">
                    <div id="pair-idle-view" class="pair-idle">
                      <div class="pair-idle-copy">
                        <h3 class="card-title">Pair a computer or phone</h3>
                        <p class="muted">Create a 10-minute pairing code, link, and QR code to pair another computer's Minnex Node (for shared AI compute) or a phone/browser device. Defaults to your Home network (LAN) address.</p>
                        <div class="address-block">
                          <span class="field-label">Reachable addresses</span>
                          <div id="lan-chips" class="chip-row"></div>
                        </div>
                      </div>
                      <button type="button" id="start-pairing-btn" class="btn btn-primary">Pair a computer or app</button>
                    </div>

                    <div id="pair-active-view" class="pair-active" hidden>
                      <div id="pair-qr-box" class="qr-frame" aria-label="Pairing QR code"></div>
                      <div class="pair-details">
                        <div class="pair-mode-row">
                          <span class="eyebrow">Active Pairing Code</span>
                          <div id="pair-address-selector" class="address-switcher" role="group" aria-label="Pairing address selector" hidden></div>
                        </div>
                        <div id="pair-code-text" class="pair-code">----</div>
                        <p id="pair-countdown" class="pair-timer">Expires in 10:00</p>
                        <p id="pair-url-text" class="pair-url mono-text"></p>
                        <p class="muted">Scan the QR code or enter the code and address on the other device.</p>
                        <div class="btn-row">
                          <button type="button" id="copy-code-btn" class="btn btn-secondary">Copy code</button>
                          <button type="button" id="copy-url-btn" class="btn btn-secondary">Copy link</button>
                          <button type="button" id="stop-pairing-btn" class="btn btn-ghost">Close window</button>
                        </div>
                      </div>
                    </div>
                  </div>

                  <div class="card">
                    <div class="card-head">
                      <h3 class="card-title">Paired devices</h3>
                      <span id="devices-count" class="meta-pill">0 paired</span>
                    </div>
                    <div id="paired-devices-list" class="stack-list"></div>
                  </div>
                </section>

                <!-- Section 5: Engines -->
                <section id="engines" class="suite-section" aria-labelledby="engines-heading">
                  <header class="page-head">
                    <div>
                      <p class="eyebrow">Model Servers &amp; Routing</p>
                      <h2 id="engines-heading" class="page-title">Engines</h2>
                      <p class="page-sub">Manage OpenAI-compatible local model servers and choose where each app function runs.</p>
                    </div>
                    <div class="btn-row">
                      <button type="button" id="discover-backends-btn" class="btn btn-secondary">Find local servers</button>
                      <button type="button" id="add-backend-open-btn" class="btn btn-primary">Add server&hellip;</button>
                    </div>
                  </header>

                  <div id="discovered-panel" class="card inline-panel" hidden>
                    <div class="card-head">
                      <h3 class="panel-heading">Discovered local model servers</h3>
                      <button type="button" id="discovered-close-btn" class="btn btn-ghost">Dismiss</button>
                    </div>
                    <div id="discovered-list" class="stack-list"></div>
                  </div>

                  <form id="add-backend-form" class="card inline-panel" hidden>
                    <h3 class="panel-heading">Add OpenAI-compatible model server</h3>
                    <div class="form-grid">
                      <div>
                        <label class="field-label" for="backend-url-input">Server URL</label>
                        <input id="backend-url-input" class="input" type="url" required placeholder="http://127.0.0.1:11434/v1" />
                      </div>
                      <div>
                        <label class="field-label" for="backend-label-input">Label</label>
                        <input id="backend-label-input" class="input" type="text" maxlength="80" placeholder="Local Ollama" />
                      </div>
                      <div>
                        <label class="field-label" for="backend-type-select">Server type</label>
                        <select id="backend-type-select" class="input">
                          <option value="openai">OpenAI-compatible (/v1)</option>
                        </select>
                      </div>
                      <div>
                        <label class="field-label" for="backend-key-input">Optional API key (stored in OS credential store)</label>
                        <input id="backend-key-input" class="input" type="password" autocomplete="off" placeholder="Leave blank for local servers" />
                      </div>
                      <div>
                        <label class="field-label" for="backend-concurrency-input">Optional max concurrent calls</label>
                        <input id="backend-concurrency-input" class="input" type="number" min="1" max="128" placeholder="Learned automatically" />
                      </div>
                    </div>
                    <div class="btn-row top-gap">
                      <button type="submit" class="btn btn-primary">Add server</button>
                      <button type="button" id="add-backend-cancel-btn" class="btn btn-ghost">Cancel</button>
                    </div>
                  </form>

                  <div id="backends-list" class="stack-list"></div>

                  <div class="card">
                    <div class="card-head">
                      <div>
                        <h3 class="card-title">Function routing</h3>
                        <p class="muted">Keep Automatic routing or pin a registered function to a model server and model.</p>
                      </div>
                      <button type="button" id="save-routes-btn" class="btn btn-primary" hidden>Save route changes</button>
                    </div>
                    <div class="table-wrap">
                      <table class="data-table">
                        <thead>
                          <tr>
                            <th scope="col">Function</th>
                            <th scope="col">Capabilities</th>
                            <th scope="col">Status</th>
                            <th scope="col">Route mode</th>
                            <th scope="col">Server &amp; model</th>
                          </tr>
                        </thead>
                        <tbody id="routes-tbody"></tbody>
                      </table>
                    </div>
                  </div>
                </section>
              </main>
            </div>
          </div>

          <!-- License Acceptance Modal -->
          <div id="license-modal" class="modal-backdrop" role="dialog" aria-modal="true" aria-labelledby="license-modal-title" hidden>
            <div class="modal-card">
              <div class="card-head">
                <div>
                  <p class="eyebrow">License Review</p>
                  <h2 id="license-modal-title" class="card-title">Review pack license</h2>
                </div>
                <button type="button" id="license-close-btn" class="btn btn-ghost">Close</button>
              </div>
              <p id="license-modal-meta" class="muted"></p>
              <pre id="license-modal-text" class="license-pre" tabindex="0">Loading license text&hellip;</pre>
              <div class="btn-row modal-actions">
                <button type="button" id="license-accept-btn" class="btn btn-primary">Accept license &amp; install</button>
                <button type="button" id="license-cancel-btn" class="btn btn-secondary">Cancel</button>
              </div>
            </div>
          </div>

          <!-- Clean up old or unused models modal -->
          <div id="prune-modal" class="modal-backdrop" role="dialog" aria-modal="true" aria-labelledby="prune-modal-title" hidden>
            <div class="modal-card">
              <div class="card-head">
                <div>
                  <p class="eyebrow">Disk Cleanup</p>
                  <h2 id="prune-modal-title" class="card-title">Clean up old or unused models</h2>
                </div>
                <button type="button" id="prune-close-btn" class="btn btn-ghost">Close</button>
              </div>
              <p id="prune-modal-summary" class="muted"></p>
              <label id="prune-include-unused-wrap" class="prune-toggle" for="prune-include-unused-checkbox" hidden>
                <input id="prune-include-unused-checkbox" type="checkbox" />
                <span>Also remove unused packs for Minnex apps not installed on this computer</span>
              </label>
              <div id="prune-modal-list" class="prune-list"></div>
              <div class="btn-row modal-actions">
                <button type="button" id="prune-confirm-btn" class="btn btn-primary">Remove selected</button>
                <button type="button" id="prune-cancel-btn" class="btn btn-secondary">Cancel</button>
              </div>
            </div>
          </div>

          <script src="/dashboard.js"></script>
        </body>
        </html>
        """;

    public const string StylesCss = """
        /* Shared Minnex suite tokens (light warm parchment default, optional dark override) */
        :root {
          --bg: #faf8f3;
          --bg-2: #f4f1e9;
          --card: #fffdf8;
          --ink: #2a2118;
          --ink-2: #6b5e4c;
          --ink-3: #9a8d78;
          --line: rgba(42, 33, 24, 0.11);
          --line-2: rgba(42, 33, 24, 0.2);
          --bar: rgba(42, 33, 24, 0.055);
          --accent: #a9761b;
          --accent-ink: #7d5610;
          --accent-on: #fffaf2;
          --accent-soft: rgba(169, 118, 27, 0.13);
          --accent-bar: rgba(169, 118, 27, 0.2);
          --ok: #2e7d52;
          --ok-soft: rgba(46, 125, 82, 0.12);
          --warn: #8a5a10;
          --warn-soft: rgba(169, 118, 27, 0.15);
          --danger: #9e2a22;
          --danger-soft: rgba(158, 42, 34, 0.12);
          --focus: 0 0 0 2px var(--bg), 0 0 0 0.25rem rgba(169, 118, 27, 0.55);
          --shadow: 0 1px 3px rgba(42, 33, 24, 0.04);
          --serif: 'Literata', Georgia, serif;
          --sans: 'Inter', system-ui, sans-serif;
          --mono: ui-monospace, "Cascadia Mono", "SF Mono", Consolas, monospace;
          --rail: 17rem;
          --radius: 12px;
          --radius-sm: 8px;
          color-scheme: light;
        }

        @media (prefers-color-scheme: dark) {
          html[data-theme="auto"] {
            --bg: #15120f;
            --bg-2: #1c1814;
            --card: #221d18;
            --ink: #f3ece0;
            --ink-2: #c4b7a5;
            --ink-3: #908270;
            --line: rgba(243, 236, 224, 0.12);
            --line-2: rgba(243, 236, 224, 0.22);
            --bar: rgba(243, 236, 224, 0.06);
            --accent: #d49a35;
            --accent-ink: #f0be67;
            --accent-on: #19130c;
            --accent-soft: rgba(212, 154, 53, 0.18);
            --accent-bar: rgba(212, 154, 53, 0.28);
            --ok: #5ec28a;
            --ok-soft: rgba(94, 194, 138, 0.16);
            --warn: #eab354;
            --warn-soft: rgba(234, 179, 84, 0.16);
            --danger: #f0766c;
            --danger-soft: rgba(240, 118, 108, 0.16);
            --shadow: 0 2px 10px rgba(0, 0, 0, 0.25);
            color-scheme: dark;
          }
        }

        html[data-theme="dark"] {
          --bg: #15120f;
          --bg-2: #1c1814;
          --card: #221d18;
          --ink: #f3ece0;
          --ink-2: #c4b7a5;
          --ink-3: #908270;
          --line: rgba(243, 236, 224, 0.12);
          --line-2: rgba(243, 236, 224, 0.22);
          --bar: rgba(243, 236, 224, 0.06);
          --accent: #d49a35;
          --accent-ink: #f0be67;
          --accent-on: #19130c;
          --accent-soft: rgba(212, 154, 53, 0.18);
          --accent-bar: rgba(212, 154, 53, 0.28);
          --ok: #5ec28a;
          --ok-soft: rgba(94, 194, 138, 0.16);
          --warn: #eab354;
          --warn-soft: rgba(234, 179, 84, 0.16);
          --danger: #f0766c;
          --danger-soft: rgba(240, 118, 108, 0.16);
          --shadow: 0 2px 10px rgba(0, 0, 0, 0.25);
          color-scheme: dark;
        }

        *, *::before, *::after {
          box-sizing: border-box;
        }

        [hidden] {
          display: none !important;
        }

        html, body {
          margin: 0;
          min-height: 100%;
          background: var(--bg);
          color: var(--ink);
          font-family: var(--sans);
          font-size: 14px;
          line-height: 1.5;
          -webkit-font-smoothing: antialiased;
        }

        .skip-link {
          position: absolute;
          left: -9999px;
          top: 8px;
          padding: 8px 16px;
          background: var(--accent);
          color: var(--accent-on);
          border-radius: 999px;
          z-index: 1000;
          text-decoration: none;
          font-weight: 600;
        }

        .skip-link:focus {
          left: 12px;
        }

        .sr-only {
          position: absolute;
          width: 1px;
          height: 1px;
          padding: 0;
          margin: -1px;
          overflow: hidden;
          clip: rect(0, 0, 0, 0);
          border: 0;
        }

        :focus-visible {
          outline: none;
          box-shadow: var(--focus);
        }

        /* Suite Shell: Left Vertical-Stem Navigation Rail + Workspace */
        .suite-shell {
          display: grid;
          grid-template-columns: var(--rail) minmax(0, 1fr);
          min-height: 100vh;
        }

        .suite-rail {
          position: sticky;
          top: 0;
          height: 100vh;
          background: var(--bg-2);
          border-right: 1px solid var(--line);
          padding: 20px 14px 16px;
          display: flex;
          flex-direction: column;
          gap: 24px;
          overflow-y: auto;
        }

        .rail-brand {
          display: flex;
          align-items: center;
          gap: 10px;
          padding: 2px 8px;
        }

        .brand-mark {
          width: 32px;
          height: 32px;
          border-radius: 8px;
          flex-shrink: 0;
        }

        .rail-wordmark {
          display: inline-flex;
          align-items: baseline;
          gap: 5px;
          font-family: var(--serif);
          font-size: 17px;
          font-weight: 600;
          letter-spacing: -0.015em;
          color: var(--ink);
        }

        .wordmark-dot {
          color: var(--accent);
          font-size: 14px;
        }

        .wordmark-app {
          color: var(--ink-2);
          font-weight: 400;
        }

        .rail-nav {
          display: flex;
          flex-direction: column;
          gap: 3px;
          flex: 1;
        }

        .rail-item {
          position: relative;
          display: flex;
          align-items: center;
          padding: 9px 14px 9px 16px;
          border-radius: 999px;
          color: var(--ink-2);
          text-decoration: none;
          font-size: 14px;
          font-weight: 500;
          transition: background 120ms ease, color 120ms ease;
        }

        .rail-item::before {
          content: "";
          position: absolute;
          left: 4px;
          top: 9px;
          bottom: 9px;
          width: 2.5px;
          border-radius: 999px;
          background: transparent;
          transition: background 120ms ease;
        }

        .rail-item:hover {
          background: var(--bar);
          color: var(--ink);
        }

        .rail-item.is-active {
          background: var(--accent-soft);
          color: var(--accent-ink);
          font-weight: 600;
        }

        .rail-item.is-active::before {
          background: var(--accent);
        }

        .rail-footer {
          display: flex;
          flex-direction: column;
          gap: 10px;
          padding-top: 12px;
          border-top: 1px solid var(--line);
        }

        .rail-status-card {
          background: var(--card);
          border: 1px solid var(--line);
          border-radius: var(--radius);
          padding: 10px 12px;
          display: flex;
          flex-direction: column;
          gap: 4px;
        }

        .rail-status-head {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 6px;
        }

        .rail-computer-name {
          font-size: 13px;
          font-weight: 600;
          color: var(--ink);
          overflow: hidden;
          text-overflow: ellipsis;
          white-space: nowrap;
        }

        .rail-status-sub {
          font-size: 12px;
          color: var(--ink-3);
        }

        .theme-group {
          display: grid;
          grid-template-columns: repeat(3, minmax(0, 1fr));
          background: var(--bar);
          border: 1px solid var(--line);
          border-radius: 999px;
          padding: 2px;
          gap: 2px;
        }

        .theme-btn {
          border: none;
          background: transparent;
          color: var(--ink-2);
          font: inherit;
          font-size: 12px;
          font-weight: 500;
          padding: 5px 6px;
          border-radius: 999px;
          cursor: pointer;
          transition: background 120ms ease, color 120ms ease;
        }

        .theme-btn.is-active {
          background: var(--card);
          color: var(--ink);
          font-weight: 600;
          box-shadow: var(--shadow);
        }

        /* Workspace */
        .suite-workspace {
          min-width: 0;
          padding: 28px 36px 72px;
        }

        .workspace-inner {
          max-width: 1120px;
          margin: 0 auto;
          display: flex;
          flex-direction: column;
          gap: 44px;
        }

        .toast-region {
          max-width: 1120px;
          margin: 0 auto 18px;
          padding: 10px 18px;
          border-radius: 999px;
          background: var(--card);
          border: 1px solid var(--line-2);
          box-shadow: var(--shadow);
          font-size: 13.5px;
          font-weight: 500;
          color: var(--ink);
        }

        .toast-region.is-error {
          border-color: var(--danger);
          background: var(--danger-soft);
          color: var(--danger);
        }

        .suite-section {
          display: flex;
          flex-direction: column;
          gap: 16px;
          scroll-margin-top: 24px;
        }

        .page-head {
          display: flex;
          align-items: flex-end;
          justify-content: space-between;
          gap: 16px;
          flex-wrap: wrap;
        }

        .eyebrow {
          margin: 0 0 2px;
          font-size: 11.5px;
          font-weight: 600;
          letter-spacing: 0.06em;
          text-transform: uppercase;
          color: var(--accent-ink);
        }

        .page-title {
          margin: 0;
          font-family: var(--serif);
          font-size: 26px;
          font-weight: 500;
          letter-spacing: -0.02em;
          line-height: 1.2;
          color: var(--ink);
        }

        .page-sub {
          margin: 4px 0 0;
          font-size: 14px;
          color: var(--ink-2);
        }

        .computer-row {
          display: flex;
          align-items: center;
          gap: 8px;
          margin-top: 4px;
          font-size: 13.5px;
          color: var(--ink-2);
        }

        .link-btn {
          background: none;
          border: none;
          padding: 0;
          color: var(--accent-ink);
          font: inherit;
          font-weight: 600;
          cursor: pointer;
          text-decoration: underline;
        }

        /* Cards & Surfaces (12px radius) */
        .card {
          background: var(--card);
          border: 1px solid var(--line);
          border-radius: var(--radius);
          padding: 18px 20px;
          box-shadow: var(--shadow);
          display: flex;
          flex-direction: column;
          gap: 14px;
        }

        .card-head {
          display: flex;
          align-items: flex-start;
          justify-content: space-between;
          gap: 12px;
          flex-wrap: wrap;
        }

        .card-title, .panel-heading {
          margin: 0;
          font-family: var(--serif);
          font-size: 17px;
          font-weight: 500;
          letter-spacing: -0.01em;
          color: var(--ink);
        }

        .muted {
          margin: 2px 0 0;
          color: var(--ink-2);
          font-size: 13px;
        }

        .muted-inline {
          color: var(--ink-3);
          font-size: 12.5px;
        }

        .warning-text {
          margin: 6px 0 0;
          color: var(--warn);
          font-size: 13px;
          font-weight: 600;
        }

        /* Pills & Badges */
        .version-pill, .meta-pill, .state-pill, .tag-pill {
          display: inline-flex;
          align-items: center;
          padding: 2px 10px;
          border-radius: 999px;
          font-size: 12px;
          font-weight: 500;
          border: 1px solid var(--line);
          background: var(--bg-2);
          color: var(--ink-2);
          white-space: nowrap;
        }

        .tag-pill-app {
          background: var(--accent-soft);
          border-color: transparent;
          color: var(--accent-ink);
        }

        .tag-pill-cat {
          background: var(--bar);
          border-color: transparent;
          color: var(--ink-2);
        }

        .state-ready {
          background: var(--ok-soft);
          color: var(--ok);
          border-color: transparent;
          font-weight: 600;
        }

        .state-running {
          background: var(--accent-soft);
          color: var(--accent-ink);
          border-color: transparent;
          font-weight: 600;
        }

        .state-paused {
          background: var(--warn-soft);
          color: var(--warn);
          border-color: transparent;
          font-weight: 600;
        }

        .state-error {
          background: var(--danger-soft);
          color: var(--danger);
          border-color: transparent;
          font-weight: 600;
        }

        /* Overview 3-column hardware readout */
        .hw-grid {
          display: grid;
          grid-template-columns: repeat(3, minmax(0, 1fr));
          gap: 14px;
        }

        .hw-card {
          gap: 4px;
          padding: 16px 18px;
        }

        .hw-label {
          font-size: 12px;
          font-weight: 600;
          text-transform: uppercase;
          letter-spacing: 0.05em;
          color: var(--ink-3);
        }

        .hw-value {
          font-size: 15px;
          font-weight: 600;
          color: var(--ink);
          overflow: hidden;
          text-overflow: ellipsis;
          white-space: nowrap;
        }

        .hw-sub {
          font-size: 12.5px;
          color: var(--ink-2);
        }

        .hw-cpu-note {
          margin: -4px 0 0;
          font-size: 13px;
          line-height: 1.45;
          color: var(--ink-3);
          max-width: 72ch;
        }

        .overview-split {
          display: grid;
          grid-template-columns: repeat(2, minmax(0, 1fr));
          gap: 14px;
        }

        .app-chips-list {
          display: flex;
          flex-wrap: wrap;
          gap: 8px;
        }

        .app-chip {
          display: inline-flex;
          align-items: center;
          gap: 7px;
          padding: 6px 12px;
          border-radius: 999px;
          border: 1px solid var(--line);
          background: var(--bg-2);
          font-size: 13px;
          font-weight: 500;
          color: var(--ink);
        }

        .app-chip-dot {
          width: 7px;
          height: 7px;
          border-radius: 50%;
          background: var(--ok);
        }

        .app-chip-count {
          color: var(--ink-3);
          font-size: 12px;
        }

        .throughput-badge {
          display: flex;
          flex-direction: column;
          align-items: flex-end;
          font-size: 13.5px;
        }

        /* Switches */
        .switches-card {
          padding: 0;
          overflow: hidden;
        }

        .switches-list {
          display: flex;
          flex-direction: column;
        }

        .switch-row {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 16px;
          padding: 14px 20px;
          cursor: pointer;
          border-bottom: 1px solid var(--line);
        }

        .switch-row:last-child {
          border-bottom: none;
        }

        .switch-copy {
          display: flex;
          flex-direction: column;
          gap: 2px;
        }

        .switch-title {
          font-weight: 600;
          font-size: 14px;
          color: var(--ink);
        }

        .switch-hint {
          font-size: 12.5px;
          color: var(--ink-2);
        }

        .switch-input {
          appearance: none;
          width: 42px;
          height: 24px;
          border-radius: 999px;
          background: var(--bar);
          border: 1px solid var(--line-2);
          position: relative;
          cursor: pointer;
          flex-shrink: 0;
          transition: background 140ms ease, border-color 140ms ease;
        }

        .switch-input::after {
          content: "";
          position: absolute;
          top: 2px;
          left: 2px;
          width: 18px;
          height: 18px;
          border-radius: 50%;
          background: var(--ink-2);
          transition: transform 140ms ease, background 140ms ease;
        }

        .switch-input:checked {
          background: var(--accent);
          border-color: var(--accent);
        }

        .switch-input:checked::after {
          transform: translateX(18px);
          background: var(--accent-on);
        }

        /* Pill Buttons (999px) */
        .btn-row, .inline-row {
          display: flex;
          align-items: center;
          gap: 8px;
          flex-wrap: wrap;
        }

        .top-gap {
          margin-top: 10px;
        }

        .btn {
          border-radius: 999px;
          font: inherit;
          font-size: 13px;
          font-weight: 600;
          padding: 7px 15px;
          cursor: pointer;
          border: 1px solid var(--line-2);
          background: var(--card);
          color: var(--ink);
          transition: background 120ms ease, border-color 120ms ease;
        }

        .btn-sm {
          font-size: 12.5px;
          padding: 5px 12px;
        }

        .btn:hover:not(:disabled) {
          background: var(--bar);
        }

        .btn:disabled {
          opacity: 0.5;
          cursor: not-allowed;
        }

        .btn-primary {
          background: var(--accent);
          border-color: var(--accent);
          color: var(--accent-on);
        }

        .btn-primary:hover:not(:disabled) {
          background: var(--accent-ink);
          border-color: var(--accent-ink);
        }

        .btn-secondary {
          background: var(--bg-2);
          border-color: var(--line-2);
        }

        .btn-ghost {
          background: transparent;
          border-color: transparent;
          color: var(--ink-2);
        }

        .btn-ghost:hover:not(:disabled) {
          background: var(--bar);
          color: var(--ink);
        }

        .btn-danger {
          background: transparent;
          color: var(--danger);
          border-color: var(--line-2);
        }

        .btn-danger:hover:not(:disabled) {
          background: var(--danger-soft);
          border-color: var(--danger);
        }

        /* Inputs & Selects */
        .field-label {
          display: block;
          font-size: 12px;
          font-weight: 600;
          color: var(--ink-2);
          margin-bottom: 5px;
        }

        .input {
          width: 100%;
          min-width: 180px;
          flex: 1;
          padding: 8px 12px;
          border-radius: var(--radius-sm);
          border: 1px solid var(--line-2);
          background: var(--bg);
          color: var(--ink);
          font: inherit;
          font-size: 13.5px;
        }

        .mono-input, .mono-text, .location-code {
          font-family: var(--mono);
        }

        .form-grid {
          display: grid;
          grid-template-columns: repeat(auto-fit, minmax(210px, 1fr));
          gap: 12px;
        }

        /* Models & Packs Two-Axis Filters */
        .location-card {
          padding: 14px 18px;
          gap: 8px;
        }

        .location-head {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          flex-wrap: wrap;
        }

        .location-copy {
          min-width: 0;
          flex: 1;
        }

        .location-code {
          display: block;
          font-size: 12.5px;
          word-break: break-all;
          color: var(--ink);
        }

        .prune-banner {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          flex-wrap: wrap;
          padding: 12px 18px;
          background: var(--bg-2);
          border-color: var(--line);
        }

        .prune-copy {
          font-size: 13.5px;
          color: var(--ink-2);
        }

        .prune-toggle {
          display: flex;
          align-items: center;
          gap: 8px;
          font-size: 13.5px;
          color: var(--ink);
          cursor: pointer;
        }

        .prune-list {
          display: flex;
          flex-direction: column;
          gap: 6px;
          max-height: 280px;
          overflow-y: auto;
          padding: 10px 12px;
          border: 1px solid var(--line);
          border-radius: var(--radius-sm);
          background: var(--bg-2);
        }

        .prune-row {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          font-size: 13px;
          padding: 6px 0;
          border-bottom: 1px solid var(--line);
        }

        .prune-row:last-child {
          border-bottom: 0;
        }

        .prune-row-meta {
          display: flex;
          flex-direction: column;
          min-width: 0;
        }

        .prune-row-title {
          font-weight: 500;
          color: var(--ink);
          word-break: break-all;
        }

        .prune-row-reason {
          font-size: 12px;
          color: var(--ink-2);
        }

        .prune-row-size {
          font-family: var(--mono);
          font-size: 12.5px;
          color: var(--ink-2);
          white-space: nowrap;
        }

        .filter-bar {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          flex-wrap: wrap;
        }

        .filter-bar-secondary {
          padding-bottom: 10px;
          border-bottom: 1px solid var(--line);
        }

        .other-app-filter-bar {
          display: flex;
          align-items: center;
          gap: 8px;
          flex-wrap: wrap;
        }

        .other-app-filter-label {
          font-size: 12px;
          font-weight: 600;
          color: var(--ink-3);
        }

        .segmented-tabs {
          display: inline-flex;
          align-items: center;
          flex-wrap: wrap;
          gap: 4px;
          background: var(--bg-2);
          border: 1px solid var(--line);
          border-radius: 999px;
          padding: 4px;
        }

        .app-tab {
          display: inline-flex;
          align-items: center;
          gap: 6px;
          border: none;
          background: transparent;
          color: var(--ink-2);
          font: inherit;
          font-size: 13px;
          font-weight: 500;
          padding: 6px 13px;
          border-radius: 999px;
          cursor: pointer;
          transition: background 120ms ease, color 120ms ease;
          white-space: nowrap;
        }

        .app-tab:hover {
          color: var(--ink);
          background: var(--bar);
        }

        .app-tab.is-active {
          background: var(--card);
          color: var(--ink);
          font-weight: 600;
          box-shadow: var(--shadow);
        }

        .tab-count {
          display: inline-flex;
          align-items: center;
          justify-content: center;
          font-variant-numeric: tabular-nums;
          font-size: 11.5px;
          font-weight: 500;
          color: var(--ink-3);
          background: var(--bar);
          padding: 0 7px;
          min-height: 18px;
          border-radius: 999px;
        }

        .app-tab.is-active .tab-count {
          background: var(--accent-soft);
          color: var(--accent-ink);
          font-weight: 600;
        }

        .category-pills {
          display: flex;
          align-items: center;
          flex-wrap: wrap;
          gap: 6px;
        }

        .cat-pill {
          display: inline-flex;
          align-items: center;
          gap: 5px;
          border: 1px solid var(--line);
          background: var(--card);
          color: var(--ink-2);
          font: inherit;
          font-size: 12.5px;
          font-weight: 500;
          padding: 5px 12px;
          border-radius: 999px;
          cursor: pointer;
          transition: background 120ms ease, color 120ms ease, border-color 120ms ease;
        }

        .cat-pill:hover {
          color: var(--ink);
          background: var(--bar);
        }

        .cat-pill.is-active {
          background: var(--accent-soft);
          border-color: var(--accent-bar);
          color: var(--accent-ink);
          font-weight: 600;
        }

        .pill-count {
          font-variant-numeric: tabular-nums;
          font-size: 11.5px;
          opacity: 0.78;
        }

        .filter-controls {
          display: flex;
          align-items: center;
          gap: 8px;
          flex-wrap: wrap;
        }

        .select-pill, .search-pill {
          border-radius: 999px;
          border: 1px solid var(--line-2);
          background: var(--card);
          color: var(--ink);
          font: inherit;
          font-size: 13px;
          padding: 6px 14px;
        }

        .select-pill {
          padding-right: 18px;
        }

        .search-pill {
          min-width: 265px;
        }

        .pack-results-bar {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          flex-wrap: wrap;
          min-height: 30px;
        }

        .pack-results-summary {
          font-size: 12.5px;
          color: var(--ink-2);
          font-variant-numeric: tabular-nums;
        }

        .pack-results-actions {
          display: flex;
          align-items: center;
          gap: 6px;
          flex-wrap: wrap;
        }

        .packs-groups {
          display: flex;
          flex-direction: column;
          gap: 16px;
        }

        .pack-group {
          display: block;
        }

        .pack-group-head {
          list-style: none;
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          flex-wrap: wrap;
          padding: 9px 14px;
          border-radius: var(--radius-sm);
          background: var(--bg-2);
          border: 1px solid var(--line);
          cursor: pointer;
          user-select: none;
          transition: background 120ms ease, border-color 120ms ease;
        }

        .pack-group-head::-webkit-details-marker {
          display: none;
        }

        .pack-group-head:hover {
          background: var(--bar);
          border-color: var(--line-2);
        }

        .pack-group-head-left {
          display: inline-flex;
          align-items: center;
          gap: 9px;
        }

        .pack-group-chevron {
          width: 7px;
          height: 7px;
          border-right: 1.75px solid var(--ink-2);
          border-bottom: 1.75px solid var(--ink-2);
          transform: rotate(-45deg);
          transition: transform 140ms ease;
          flex-shrink: 0;
        }

        .pack-group[open] .pack-group-chevron {
          transform: rotate(45deg);
        }

        .pack-group-title {
          margin: 0;
          font-family: var(--serif);
          font-size: 15.5px;
          font-weight: 500;
          color: var(--ink);
        }

        .pack-group-stats {
          font-size: 12.5px;
          color: var(--ink-2);
          font-weight: 500;
          font-variant-numeric: tabular-nums;
        }

        .pack-group[open] .pack-grid {
          margin-top: 10px;
        }

        .pack-grid {
          display: grid;
          grid-template-columns: repeat(auto-fill, minmax(310px, 1fr));
          gap: 12px;
        }

        .pack-card {
          background: var(--card);
          border: 1px solid var(--line);
          border-radius: var(--radius);
          padding: 15px 16px;
          box-shadow: var(--shadow);
          display: flex;
          flex-direction: column;
          justify-content: space-between;
          gap: 12px;
        }

        .pack-desc {
          margin: 3px 0 0;
          font-size: 13px;
          color: var(--ink-2);
          line-height: 1.45;
        }

        .pack-tags {
          display: flex;
          flex-wrap: wrap;
          gap: 5px;
          margin-top: 6px;
        }

        .pack-meta {
          font-size: 12px;
          color: var(--ink-3);
          margin-top: 6px;
        }

        .pack-progress {
          width: 100%;
          height: 6px;
          appearance: none;
          border: none;
          border-radius: 999px;
          overflow: hidden;
          background: var(--bar);
        }

        .pack-progress::-webkit-progress-bar {
          background: var(--bar);
          border-radius: 999px;
        }

        .pack-progress::-webkit-progress-value {
          background: var(--accent);
          border-radius: 999px;
        }

        .pack-progress::-moz-progress-bar {
          background: var(--accent);
          border-radius: 999px;
        }

        /* Quiet collapsed shelf for non-installed apps */
        .other-apps-shelf {
          background: var(--bg-2);
          border: 1px solid var(--line);
          border-radius: var(--radius);
          padding: 12px 18px;
        }

        .other-apps-summary {
          list-style: none;
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 12px;
          cursor: pointer;
          flex-wrap: wrap;
        }

        .other-apps-summary::-webkit-details-marker {
          display: none;
        }

        .other-apps-copy {
          display: flex;
          flex-direction: column;
          gap: 2px;
        }

        .other-apps-title {
          font-size: 14px;
          font-weight: 600;
          color: var(--ink-2);
        }

        .other-apps-body {
          margin-top: 14px;
          padding-top: 14px;
          border-top: 1px solid var(--line);
        }

        /* Lists (Computers, Paired devices, Backends) */
        .stack-list {
          display: flex;
          flex-direction: column;
          gap: 10px;
        }

        .list-item {
          background: var(--card);
          border: 1px solid var(--line);
          border-radius: var(--radius);
          padding: 14px 18px;
          box-shadow: var(--shadow);
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 14px;
          flex-wrap: wrap;
        }

        .item-main {
          display: flex;
          flex-direction: column;
          gap: 4px;
          min-width: 0;
          flex: 1;
        }

        .item-title-row {
          display: flex;
          align-items: center;
          gap: 7px;
          flex-wrap: wrap;
        }

        .item-title {
          font-weight: 600;
          font-size: 14.5px;
          color: var(--ink);
        }

        .item-sub {
          font-size: 12.5px;
          color: var(--ink-2);
          word-break: break-word;
        }

        .chip-row {
          display: flex;
          flex-wrap: wrap;
          gap: 6px;
        }

        .chip {
          display: inline-flex;
          align-items: center;
          padding: 3px 10px;
          border-radius: 999px;
          background: var(--bg-2);
          border: 1px solid var(--line);
          font-family: var(--mono);
          font-size: 12px;
          color: var(--ink);
        }

        /* LAN-First Pairing Card & Strictly Contained QR Code */
        .pairing-card {
          padding: 20px 22px;
        }

        .pair-idle {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 18px;
          flex-wrap: wrap;
        }

        .pair-idle-copy {
          flex: 1;
          min-width: 240px;
          display: flex;
          flex-direction: column;
          gap: 8px;
        }

        .address-block {
          margin-top: 4px;
        }

        .pair-active {
          display: flex;
          align-items: center;
          gap: 24px;
          flex-wrap: wrap;
        }

        .qr-frame {
          background: #ffffff;
          padding: 12px;
          border-radius: var(--radius);
          border: 1px solid var(--line-2);
          width: 192px;
          height: 192px;
          max-width: 100%;
          display: flex;
          align-items: center;
          justify-content: center;
          flex-shrink: 0;
          overflow: hidden;
        }

        .qr-frame svg {
          display: block;
          width: 100%;
          height: 100%;
          max-width: 168px;
          max-height: 168px;
        }

        .pair-details {
          display: flex;
          flex-direction: column;
          gap: 8px;
          min-width: 240px;
          flex: 1;
        }

        .pair-mode-row {
          display: flex;
          align-items: center;
          justify-content: space-between;
          gap: 10px;
          flex-wrap: wrap;
        }

        .address-switcher {
          display: inline-flex;
          align-items: center;
          gap: 3px;
          background: var(--bg-2);
          border: 1px solid var(--line);
          border-radius: 999px;
          padding: 3px;
        }

        .addr-pill {
          border: none;
          background: transparent;
          color: var(--ink-2);
          font: inherit;
          font-size: 12px;
          font-weight: 500;
          padding: 4px 11px;
          border-radius: 999px;
          cursor: pointer;
          white-space: nowrap;
        }

        .addr-pill.is-active {
          background: var(--card);
          color: var(--ink);
          font-weight: 600;
          box-shadow: var(--shadow);
        }

        .pair-code {
          font-family: var(--mono);
          font-size: 28px;
          font-weight: 700;
          letter-spacing: 0.08em;
          color: var(--ink);
          line-height: 1.1;
        }

        .pair-timer {
          margin: 0;
          font-size: 13px;
          font-weight: 600;
          color: var(--accent-ink);
        }

        .pair-url {
          margin: 0;
          font-size: 12px;
          color: var(--ink-2);
          word-break: break-all;
        }

        /* Function Routing Table */
        .table-wrap {
          overflow-x: auto;
          border: 1px solid var(--line);
          border-radius: var(--radius-sm);
        }

        .data-table {
          width: 100%;
          border-collapse: collapse;
          font-size: 13px;
        }

        .data-table th, .data-table td {
          text-align: left;
          padding: 10px 12px;
          border-bottom: 1px solid var(--line);
          vertical-align: middle;
        }

        .data-table th {
          font-size: 11.5px;
          font-weight: 600;
          text-transform: uppercase;
          letter-spacing: 0.05em;
          color: var(--ink-2);
          background: var(--bg-2);
        }

        .data-table tr:last-child td {
          border-bottom: none;
        }

        .route-controls {
          display: flex;
          gap: 8px;
          flex-wrap: wrap;
        }

        .route-select {
          min-width: 150px;
          padding: 6px 10px;
          border-radius: 999px;
          border: 1px solid var(--line-2);
          background: var(--bg);
          color: var(--ink);
          font: inherit;
          font-size: 12.5px;
        }

        .empty-state {
          padding: 18px;
          border-radius: var(--radius);
          border: 1px dashed var(--line-2);
          color: var(--ink-2);
          font-size: 13px;
          text-align: center;
          background: var(--bg-2);
        }

        /* Modal */
        .modal-backdrop {
          position: fixed;
          inset: 0;
          background: rgba(21, 18, 15, 0.52);
          z-index: 100;
          display: flex;
          align-items: center;
          justify-content: center;
          padding: 20px;
        }

        .modal-card {
          width: 100%;
          max-width: 680px;
          max-height: 88vh;
          background: var(--card);
          border: 1px solid var(--line-2);
          border-radius: var(--radius);
          padding: 22px;
          box-shadow: 0 12px 32px rgba(42, 33, 24, 0.16);
          display: flex;
          flex-direction: column;
          gap: 14px;
        }

        .license-pre {
          margin: 0;
          padding: 14px;
          border-radius: var(--radius-sm);
          background: var(--bg-2);
          border: 1px solid var(--line);
          font-family: var(--mono);
          font-size: 12.5px;
          line-height: 1.45;
          overflow: auto;
          max-height: 48vh;
          white-space: pre-wrap;
          word-break: break-word;
        }

        .modal-actions {
          justify-content: flex-end;
        }

        @media (max-width: 960px) {
          .suite-shell {
            grid-template-columns: minmax(0, 1fr);
          }
          .suite-rail {
            position: static;
            height: auto;
            border-right: none;
            border-bottom: 1px solid var(--line);
            gap: 14px;
          }
          .rail-nav {
            flex-direction: row;
            flex-wrap: wrap;
          }
          .rail-item::before {
            display: none;
          }
          .suite-workspace {
            padding: 20px 16px 56px;
          }
          .hw-grid, .overview-split {
            grid-template-columns: minmax(0, 1fr);
          }
          .pack-grid {
            grid-template-columns: minmax(0, 1fr);
          }
        }
        """;

    public const string ScriptJs = """
        (function () {
          "use strict";

          let state = null;
          let draftRoutes = null;
          let routesDirty = false;
          let activeLicensePack = null;
          let countdownTimer = null;
          let expiredRefreshFor = null;
          let pollTimer = null;

          // Multi-app Models & Packs filter & sort state
          let activeAppScope = "your-apps";
          let activeOtherApp = "";
          let activeCategory = "all";
          let activeStatus = "all";
          let activeSort = "category";
          let searchQuery = "";
          let selectedPairUrl = "";
          const collapsedGroups = new Set();
          let renderedGroupKeys = [];

          const $ = (id) => document.getElementById(id);

          const CATEGORIES = [
            { id: "all", label: "All" },
            { id: "vision", label: "Vision" },
            { id: "maps-places", label: "Maps & Places" },
            { id: "books-texts", label: "Books & Texts" },
            { id: "reference-data", label: "Reference & Data" },
            { id: "speech-audio", label: "Speech & Audio" },
            { id: "text-search", label: "Text & Search" },
          ];

          function showToast(message, isError) {
            const el = $("toast-region");
            el.textContent = message;
            el.classList.toggle("is-error", Boolean(isError));
            el.hidden = false;
            window.clearTimeout(showToast._timer);
            showToast._timer = window.setTimeout(() => {
              el.hidden = true;
            }, 4500);
          }

          async function api(path, options) {
            const init = Object.assign({ credentials: "same-origin", headers: {} }, options || {});
            if (init.body && typeof init.body !== "string") {
              init.headers["Content-Type"] = "application/json";
              init.body = JSON.stringify(init.body);
            }
            const res = await fetch(path, init);
            if (res.status === 204) return null;
            const contentType = res.headers.get("Content-Type") || "";
            const isJson = contentType.includes("application/json");
            const payload = isJson ? await res.json() : await res.text();
            if (!res.ok) {
              const msg = isJson && payload && payload.error && payload.error.message
                ? payload.error.message
                : "Request failed (" + res.status + ").";
              throw new Error(msg);
            }
            return { payload, headers: res.headers };
          }

          function formatBytes(bytes) {
            if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "0 MB";
            if (bytes >= 1073741824) return (bytes / 1073741824).toFixed(1) + " GB";
            if (bytes >= 1048576) return (bytes / 1048576).toFixed(1) + " MB";
            if (bytes >= 1024) return Math.round(bytes / 1024) + " KB";
            return bytes + " B";
          }

          function formatMemory(bytes) {
            if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "Unknown";
            const gb = bytes / 1073741824;
            return (gb >= 10 ? Math.round(gb) : gb.toFixed(1)) + " GB";
          }

          function formatSeconds(sec) {
            if (typeof sec !== "number" || !Number.isFinite(sec) || sec <= 0) return "0:00";
            const total = Math.max(0, Math.ceil(sec));
            const m = Math.floor(total / 60);
            const s = total % 60;
            return m + ":" + (s < 10 ? "0" + s : s);
          }

          function appLabel(appId) {
            if (!appId) return "Shared core";
            const lower = String(appId).toLowerCase();
            if (lower === "photos") return "Photos";
            if (lower === "studio") return "Studio";
            if (lower === "conversations") return "Conversations";
            if (lower === "study") return "Study";
            if (lower === "shared") return "Shared core";
            return lower.charAt(0).toUpperCase() + lower.slice(1);
          }

          function applyTheme(theme) {
            const chosen = theme === "dark" || theme === "auto" ? theme : "light";
            document.documentElement.setAttribute("data-theme", chosen);
            try { localStorage.setItem("minnex_node_theme", chosen); } catch (_) {}
            document.querySelectorAll("[data-set-theme]").forEach((btn) => {
              const active = btn.getAttribute("data-set-theme") === chosen;
              btn.classList.toggle("is-active", active);
              btn.setAttribute("aria-pressed", active ? "true" : "false");
            });
          }

          function initTheme() {
            let saved = "light";
            try { saved = localStorage.getItem("minnex_node_theme") || "light"; } catch (_) {}
            applyTheme(saved);
            document.querySelectorAll("[data-set-theme]").forEach((btn) => {
              btn.addEventListener("click", () => applyTheme(btn.getAttribute("data-set-theme")));
            });
          }

          function initRailNav() {
            const links = Array.from(document.querySelectorAll(".rail-item[data-nav]"));
            const setActive = (id) => {
              const normalized = id === "compute" ? "overview" : (id === "models" ? "packs" : (id === "network" ? "pair" : id));
              links.forEach((link) => {
                const match = link.getAttribute("data-nav") === normalized;
                link.classList.toggle("is-active", match);
                if (match) link.setAttribute("aria-current", "page");
                else link.removeAttribute("aria-current");
              });
            };
            links.forEach((link) => {
              link.addEventListener("click", () => setActive(link.getAttribute("data-nav")));
            });
            if (window.location.hash) {
              setActive(window.location.hash.replace(/^#/, ""));
            }
            window.addEventListener("hashchange", () => {
              setActive(window.location.hash.replace(/^#/, "") || "overview");
            });
          }

          function clearChildren(el) {
            while (el.firstChild) el.removeChild(el.firstChild);
          }

          function makePill(text, cls) {
            const span = document.createElement("span");
            span.className = cls || "meta-pill";
            span.textContent = text;
            return span;
          }

          function renderOverviewAndComputers(data) {
            const status = data.status || {};
            const hw = status.node || {};
            const pool = status.pool || {};
            const controls = data.controls || status.controls || {};
            const pause = controls.pause || pool.pause || {};
            const autostart = controls.autostart || {};
            const tray = controls.tray || {};

            const version = "v" + (data.version || status.version || "0.9.0");
            $("node-version").textContent = version;
            const compName = (data.network && data.network.computerName) || hw.computerName || "Minnex Node";
            $("computer-name-label").textContent = compName;
            $("rail-computer-name").textContent = compName;
            if ($("rename-form").hidden) {
              $("computer-name-input").value = compName;
            }

            const badge = $("status-badge");
            const railSub = $("rail-status-sub");
            if (pause.paused) {
              badge.textContent = "Paused";
              badge.className = "state-pill state-paused";
              railSub.textContent = pause.mode === "timed" && typeof pause.remainingSeconds === "number"
                ? ("Paused (" + Math.max(1, Math.ceil(pause.remainingSeconds / 60)) + " min left)")
                : "Paused until resumed";
            } else if ((pool.remainingQueueItems || 0) > 0 || hw.state === "running") {
              badge.textContent = "Running";
              badge.className = "state-pill state-running";
              railSub.textContent = (pool.remainingQueueItems || 0) + " queued";
            } else {
              badge.textContent = "Ready";
              badge.className = "state-pill state-ready";
              railSub.textContent = "Local runtime idle";
            }

            // 3-column hardware readout: Processor, Graphics, Memory
            $("hw-cpu").textContent = hw.cpuModel || "Local processor";
            const cores = hw.cpuCores || 1;
            $("hw-cores").textContent = cores + (cores === 1 ? " logical core" : " logical cores");

            $("hw-gpu").textContent = hw.gpuModel || "CPU execution";
            $("hw-vram").textContent = hw.gpuVramBytes ? (formatBytes(hw.gpuVramBytes) + " VRAM") : "Shared or system memory";

            const cpuNote = $("hw-cpu-note");
            if (cpuNote) {
              const rawGpu = typeof hw.gpuModel === "string" ? hw.gpuModel.trim() : "";
              const hasGpu = rawGpu.length > 0 && !/^(unknown(\s+gpu)?|gpu)$/i.test(rawGpu);
              cpuNote.hidden = hasGpu;
            }

            const memBytes = typeof data.memoryBytes === "number" && data.memoryBytes > 0
              ? data.memoryBytes
              : (hw.memoryBytes || 0);
            $("hw-memory").textContent = memBytes > 0 ? formatMemory(memBytes) : "Auto-detected";
            $("hw-memory-sub").textContent = memBytes > 0 ? "Total system memory" : "Managed by OS";

            // Connected local Minnex apps
            const appsList = $("connected-apps-list");
            clearChildren(appsList);
            const installedApps = Array.isArray(data.apps)
              ? data.apps.filter((a) => a && a.installed)
              : [];
            $("connected-apps-count").textContent = installedApps.length + " connected";
            if (installedApps.length === 0) {
              appsList.appendChild(makePill("No local Minnex apps registered yet", "meta-pill"));
            } else {
              installedApps.forEach((app) => {
                const chip = document.createElement("span");
                chip.className = "app-chip";
                const dot = document.createElement("span");
                dot.className = "app-chip-dot";
                dot.setAttribute("aria-hidden", "true");
                chip.appendChild(dot);
                const label = document.createElement("span");
                label.textContent = app.label || appLabel(app.id);
                chip.appendChild(label);
                const metaParts = [];
                if (app.functionCount > 0) {
                  metaParts.push(app.functionCount + (app.functionCount === 1 ? " fn" : " fns"));
                }
                if (app.packCount > 0) {
                  metaParts.push(app.packCount + (app.packCount === 1 ? " pack" : " packs"));
                }
                if (metaParts.length > 0) {
                  const count = document.createElement("span");
                  count.className = "app-chip-count";
                  count.textContent = metaParts.join(" · ");
                  chip.appendChild(count);
                }
                appsList.appendChild(chip);
              });
            }

            // Activity & Pause
            const speed = typeof pool.combinedItemsPerSecond === "number" ? pool.combinedItemsPerSecond.toFixed(1) : "0.0";
            $("hw-throughput").textContent = speed + " items/s";
            const queued = pool.remainingQueueItems || 0;
            if (queued > 0 && typeof pool.estimatedRemainingSeconds === "number") {
              $("hw-queue").textContent = queued + " queued, ETA " + formatSeconds(pool.estimatedRemainingSeconds);
            } else if (queued > 0) {
              $("hw-queue").textContent = queued + " items in queue";
            } else {
              $("hw-queue").textContent = "Queue idle";
            }

            if (pause.paused) {
              $("resume-btn").hidden = false;
              if (pause.mode === "timed" && typeof pause.remainingSeconds === "number") {
                $("pause-summary").textContent = "Paused (" + Math.max(1, Math.ceil(pause.remainingSeconds / 60)) + " min left).";
              } else {
                $("pause-summary").textContent = "Paused until resumed.";
              }
            } else {
              $("resume-btn").hidden = true;
              $("pause-summary").textContent = "AI jobs run normally.";
            }

            $("sw-remote-compute").checked = Boolean(controls.allowRemoteCompute);
            $("sw-autostart").checked = Boolean(autostart.enabled);
            $("sw-autostart").disabled = autostart.supported === false;
            $("sw-tray").checked = tray.enabled !== false;
            $("tray-hint").textContent = tray.active
              ? "Tray icon active (" + tray.backend + ")."
              : (tray.enabled === false ? "Tray icon hidden by preference." : "Quick menu for status, pairing, and pause controls.");

            // Connected computers (compute pool)
            const poolContainer = $("pool-nodes-list");
            clearChildren(poolContainer);
            const nodes = Array.isArray(pool.nodes) ? pool.nodes : [];
            if (nodes.length === 0) {
              const empty = document.createElement("div");
              empty.className = "empty-state";
              empty.textContent = "This computer is ready for local AI jobs. Add another computer to share batch work.";
              poolContainer.appendChild(empty);
              return;
            }

            nodes.forEach((node) => {
              const row = document.createElement("div");
              row.className = "list-item";

              const main = document.createElement("div");
              main.className = "item-main";

              const titleRow = document.createElement("div");
              titleRow.className = "item-title-row";
              const title = document.createElement("span");
              title.className = "item-title";
              title.textContent = node.computerName || node.id;
              titleRow.appendChild(title);
              titleRow.appendChild(makePill(node.isLocal ? "This computer" : "Paired computer"));

              const stClass = !node.enabled || node.state === "paused"
                ? "state-pill state-paused"
                : (!node.online ? "state-pill state-error" : (node.state === "running" ? "state-pill state-running" : "state-pill state-ready"));
              const stLabel = !node.enabled ? "Disabled" : (!node.online ? "Offline" : (node.state === "paused" ? "Paused" : (node.state === "running" ? "Running" : "Online")));
              titleRow.appendChild(makePill(stLabel, stClass));

              if (node.modelSyncStatus || node.isLocal) {
                const syncText = node.isLocal ? "Local catalog" : node.modelSyncStatus;
                titleRow.appendChild(makePill(syncText, "tag-pill tag-pill-cat"));
              }
              main.appendChild(titleRow);

              const sub = document.createElement("div");
              sub.className = "item-sub";
              const hwParts = [];
              if (node.gpuModel) hwParts.push(node.gpuModel);
              if (node.cpuModel) hwParts.push(node.cpuModel + " (" + (node.cpuCores || 1) + " cores)");
              hwParts.push((node.itemsPerSecond || 0).toFixed(1) + " items/s");
              sub.textContent = hwParts.join(" · ");
              main.appendChild(sub);
              row.appendChild(main);

              if (!node.isLocal) {
                const actions = document.createElement("div");
                actions.className = "btn-row";

                const toggleBtn = document.createElement("button");
                toggleBtn.type = "button";
                toggleBtn.className = "btn btn-secondary btn-sm";
                toggleBtn.textContent = node.enabled ? "Disable" : "Enable";
                toggleBtn.addEventListener("click", async () => {
                  try {
                    await api("/v1/pool/nodes/" + encodeURIComponent(node.id), {
                      method: "PATCH",
                      body: { enabled: !node.enabled },
                    });
                    showToast((node.enabled ? "Disabled " : "Enabled ") + (node.computerName || node.id) + ".");
                    await refreshAll();
                  } catch (err) {
                    showToast(err.message, true);
                  }
                });

                const removeBtn = document.createElement("button");
                removeBtn.type = "button";
                removeBtn.className = "btn btn-danger btn-sm";
                removeBtn.textContent = "Remove";
                removeBtn.addEventListener("click", async () => {
                  try {
                    await api("/v1/pool/nodes/" + encodeURIComponent(node.id), { method: "DELETE" });
                    showToast("Removed " + (node.computerName || node.id) + " from computers.");
                    await refreshAll();
                  } catch (err) {
                    showToast(err.message, true);
                  }
                });

                actions.appendChild(toggleBtn);
                actions.appendChild(removeBtn);
                row.appendChild(actions);
              }

              poolContainer.appendChild(row);
            });
          }

          function parseTrustedQrSvg(svgMarkup) {
            if (!svgMarkup || typeof svgMarkup !== "string") return null;
            const doc = new DOMParser().parseFromString(svgMarkup, "image/svg+xml");
            const svg = doc.documentElement;
            if (!svg || svg.nodeName.toLowerCase() !== "svg") return null;
            svg.removeAttribute("width");
            svg.removeAttribute("height");
            return document.importNode(svg, true);
          }

          function updateCountdown(expiresIso) {
            window.clearInterval(countdownTimer);
            const targetMs = Date.parse(expiresIso);
            if (!Number.isFinite(targetMs)) return;
            const tick = () => {
              const remSec = Math.max(0, Math.ceil((targetMs - Date.now()) / 1000));
              $("pair-countdown").textContent = remSec > 0
                ? "Expires in " + formatSeconds(remSec)
                : "Pairing window expired";
              if (remSec <= 0) {
                window.clearInterval(countdownTimer);
                if (expiredRefreshFor !== expiresIso) {
                  expiredRefreshFor = expiresIso;
                  window.setTimeout(refreshAll, 1000);
                }
              }
            };
            tick();
            countdownTimer = window.setInterval(tick, 1000);
          }

          function sortPairingOptionsLanFirst(options) {
            const rank = (kind) => {
              if (kind === "lan") return 0;
              if (kind === "tailscale") return 1;
              if (kind === "virtual") return 2;
              return 3;
            };
            return options.slice().sort((a, b) => rank(a.kind) - rank(b.kind));
          }

          function applyPairingOption(opt) {
            $("pair-url-text").textContent = (opt && opt.pairUrl) || "";
            const qrBox = $("pair-qr-box");
            clearChildren(qrBox);
            const svgNode = parseTrustedQrSvg(opt && opt.qrSvg);
            if (svgNode) qrBox.appendChild(svgNode);
          }

          function renderPairAndDevices(data) {
            const net = data.network || {};
            $("sw-network-enabled").checked = Boolean(net.enabled);
            $("tls-mode-pill").textContent = net.listening
              ? ("TLS 1.3 · " + (net.tlsMode || "active"))
              : "Gateway off";

            const chips = $("lan-chips");
            clearChildren(chips);
            const addrs = Array.isArray(data.lanAddresses) ? data.lanAddresses : [];
            if (net.gatewayUrl) {
              chips.appendChild(makePill(net.gatewayUrl, "chip"));
            }
            addrs.forEach((ip) => {
              const label = net.port && net.listening ? (ip + ":" + net.port) : ip;
              chips.appendChild(makePill(label, "chip"));
            });
            if (!chips.firstChild) {
              chips.appendChild(makePill("127.0.0.1 (local only)", "chip"));
            }

            const session = data.activePairing;
            if (session && session.code) {
              $("pair-idle-view").hidden = true;
              $("pair-active-view").hidden = false;
              $("pair-code-text").textContent = session.code;
              const rawOptions = Array.isArray(session.addresses) ? session.addresses : [];
              const options = sortPairingOptionsLanFirst(rawOptions);
              const selector = $("pair-address-selector");
              clearChildren(selector);
              let activeOpt = null;
              if (options.length > 0) {
                activeOpt = options.find((o) => o.pairUrl === selectedPairUrl)
                  || options.find((o) => o.kind === "lan")
                  || options.find((o) => o.pairUrl === session.pairUrl)
                  || options[0];
                selectedPairUrl = activeOpt.pairUrl;
                if (options.length > 1) {
                  selector.hidden = false;
                  options.forEach((opt) => {
                    const btn = document.createElement("button");
                    btn.type = "button";
                    btn.className = "addr-pill" + (opt.pairUrl === activeOpt.pairUrl ? " is-active" : "");
                    const kindLabel = opt.kind === "lan"
                      ? "Home network (LAN)"
                      : (opt.kind === "tailscale" ? "Tailscale" : (opt.kind === "virtual" ? "Virtual" : "Address"));
                    btn.textContent = kindLabel;
                    btn.title = opt.address || opt.pairUrl;
                    btn.addEventListener("click", () => {
                      selectedPairUrl = opt.pairUrl;
                      applyPairingOption(opt);
                      Array.from(selector.children).forEach((el) => el.classList.remove("is-active"));
                      btn.classList.add("is-active");
                    });
                    selector.appendChild(btn);
                  });
                } else {
                  selector.hidden = true;
                }
                applyPairingOption(activeOpt);
              } else {
                selector.hidden = true;
                selectedPairUrl = session.pairUrl || session.gatewayUrl || "";
                applyPairingOption({ pairUrl: selectedPairUrl, qrSvg: session.qrSvg });
              }
              updateCountdown(session.expiresAt);
            } else {
              window.clearInterval(countdownTimer);
              selectedPairUrl = "";
              $("pair-idle-view").hidden = false;
              $("pair-active-view").hidden = true;
            }

            const devices = Array.isArray(net.devices) ? net.devices : [];
            $("devices-count").textContent = devices.length + " paired";
            const devList = $("paired-devices-list");
            clearChildren(devList);
            if (devices.length === 0) {
              const empty = document.createElement("div");
              empty.className = "empty-state";
              empty.textContent = "No paired devices yet.";
              devList.appendChild(empty);
              return;
            }

            devices.forEach((dev) => {
              const row = document.createElement("div");
              row.className = "list-item";
              const main = document.createElement("div");
              main.className = "item-main";
              const titleRow = document.createElement("div");
              titleRow.className = "item-title-row";
              const name = document.createElement("span");
              name.className = "item-title";
              name.textContent = dev.label || dev.id;
              titleRow.appendChild(name);
              titleRow.appendChild(makePill(dev.kind || "device"));
              main.appendChild(titleRow);

              const sub = document.createElement("div");
              sub.className = "item-sub";
              const activeDate = dev.lastActiveAt ? new Date(dev.lastActiveAt).toLocaleString() : "recently";
              sub.textContent = "Last active: " + activeDate;
              main.appendChild(sub);
              row.appendChild(main);

              const removeBtn = document.createElement("button");
              removeBtn.type = "button";
              removeBtn.className = "btn btn-danger btn-sm";
              removeBtn.textContent = "Remove";
              removeBtn.addEventListener("click", async () => {
                try {
                  await api("/v1/network/devices/" + encodeURIComponent(dev.id), { method: "DELETE" });
                  showToast("Revoked paired device " + (dev.label || dev.id) + ".");
                  await refreshAll();
                } catch (err) {
                  showToast(err.message, true);
                }
              });
              row.appendChild(removeBtn);
              devList.appendChild(row);
            });
          }

          function cloneRoutes(routes) {
            const base = routes && typeof routes === "object" ? routes : {};
            const def = base.default && typeof base.default === "object"
              ? Object.assign({}, base.default)
              : { kind: "auto" };
            const fns = {};
            if (base.functions && typeof base.functions === "object") {
              Object.keys(base.functions).forEach((k) => {
                fns[k] = Object.assign({}, base.functions[k]);
              });
            }
            return { default: def, functions: fns };
          }

          function renderBackendsAndRoutes(data) {
            const backends = Array.isArray(data.backends) ? data.backends : [];
            const functions = Array.isArray(data.functions) ? data.functions : [];
            if (!routesDirty || !draftRoutes) {
              draftRoutes = cloneRoutes(data.routes);
              routesDirty = false;
            }
            $("save-routes-btn").hidden = !routesDirty;

            const list = $("backends-list");
            clearChildren(list);
            if (backends.length === 0) {
              const empty = document.createElement("div");
              empty.className = "empty-state";
              empty.textContent = "No external model servers configured. Built-in ONNX models run automatically.";
              list.appendChild(empty);
            } else {
              backends.forEach((server) => {
                const row = document.createElement("div");
                row.className = "list-item";
                const main = document.createElement("div");
                main.className = "item-main";

                const titleRow = document.createElement("div");
                titleRow.className = "item-title-row";
                const title = document.createElement("span");
                title.className = "item-title";
                title.textContent = server.label || server.url;
                titleRow.appendChild(title);

                const ok = server.state === "available";
                titleRow.appendChild(makePill(ok ? "Available" : "Unavailable", ok ? "state-pill state-ready" : "state-pill state-paused"));
                titleRow.appendChild(makePill(server["local"] ? "Local network" : "External URL"));
                if (server.hasKey) titleRow.appendChild(makePill("API key saved"));
                titleRow.appendChild(makePill("Concurrency: " + (server.concurrency || 1)));
                main.appendChild(titleRow);

                const sub = document.createElement("div");
                sub.className = "item-sub mono-text";
                sub.textContent = server.url;
                main.appendChild(sub);

                const models = Array.isArray(server.models) ? server.models : [];
                if (models.length > 0) {
                  const chipRow = document.createElement("div");
                  chipRow.className = "chip-row top-gap";
                  models.slice(0, 12).forEach((m) => {
                    const caps = Array.isArray(m.capabilities) && m.capabilities.length > 0
                      ? " (" + m.capabilities.join(", ") + ")"
                      : "";
                    chipRow.appendChild(makePill(m.id + caps, "chip"));
                  });
                  main.appendChild(chipRow);
                }

                row.appendChild(main);

                const removeBtn = document.createElement("button");
                removeBtn.type = "button";
                removeBtn.className = "btn btn-danger btn-sm";
                removeBtn.textContent = "Remove";
                removeBtn.addEventListener("click", async () => {
                  try {
                    await api("/v1/backends/" + encodeURIComponent(server.id), { method: "DELETE" });
                    showToast("Removed server " + (server.label || server.url) + ".");
                    await refreshAll();
                  } catch (err) {
                    showToast(err.message, true);
                  }
                });
                row.appendChild(removeBtn);
                list.appendChild(row);
              });
            }

            const tbody = $("routes-tbody");
            clearChildren(tbody);
            const rowsToRender = [
              {
                isDefault: true,
                id: "default",
                label: "Default route",
                capabilities: ["all capabilities"],
                state: "ready",
              },
              ...functions.map((fn) => ({
                isDefault: false,
                id: fn.id,
                label: fn.id,
                capabilities: fn.capabilities || [],
                state: fn.state || "ready",
                reason: fn.reason || "",
              })),
            ];

            rowsToRender.forEach((entry) => {
              const tr = document.createElement("tr");

              const tdFn = document.createElement("td");
              const fnStrong = document.createElement("strong");
              fnStrong.textContent = entry.label;
              tdFn.appendChild(fnStrong);
              if (entry.reason) {
                const reasonDiv = document.createElement("div");
                reasonDiv.className = "item-sub";
                reasonDiv.textContent = entry.reason;
                tdFn.appendChild(reasonDiv);
              }
              tr.appendChild(tdFn);

              const tdCap = document.createElement("td");
              tdCap.textContent = entry.capabilities.join(", ");
              tr.appendChild(tdCap);

              const tdState = document.createElement("td");
              const stCls = entry.state === "ready"
                ? "state-pill state-ready"
                : (entry.state === "unavailable" ? "state-pill state-error" : "state-pill state-paused");
              tdState.appendChild(makePill(entry.state, stCls));
              tr.appendChild(tdState);

              const currentRoute = entry.isDefault
                ? (draftRoutes.default || { kind: "auto" })
                : (draftRoutes.functions[entry.id] || { kind: "auto" });

              const tdKind = document.createElement("td");
              const modeSelect = document.createElement("select");
              modeSelect.className = "route-select";
              modeSelect.setAttribute("aria-label", "Route mode for " + entry.label);

              const optAuto = document.createElement("option");
              optAuto.value = "auto";
              optAuto.textContent = "Automatic";
              modeSelect.appendChild(optAuto);

              const optUrl = document.createElement("option");
              optUrl.value = "url";
              optUrl.textContent = "Assign server & model";
              optUrl.disabled = backends.length === 0 && currentRoute.kind !== "url";
              modeSelect.appendChild(optUrl);

              modeSelect.value = currentRoute.kind === "url" ? "url" : "auto";
              tdKind.appendChild(modeSelect);
              tr.appendChild(tdKind);

              const tdTarget = document.createElement("td");
              const targetWrap = document.createElement("div");
              targetWrap.className = "route-controls";

              if (modeSelect.value === "url") {
                const bkSelect = document.createElement("select");
                bkSelect.className = "route-select";
                bkSelect.setAttribute("aria-label", "Server for " + entry.label);
                backends.forEach((server) => {
                  const opt = document.createElement("option");
                  opt.value = server.id;
                  opt.textContent = server.label || server.url;
                  bkSelect.appendChild(opt);
                });
                if (currentRoute.backend) bkSelect.value = currentRoute.backend;
                const chosenBk = backends.find((b) => b.id === bkSelect.value) || backends[0];

                const modelInput = document.createElement("input");
                modelInput.type = "text";
                modelInput.className = "route-select mono-input";
                modelInput.placeholder = "Model ID";
                modelInput.setAttribute("aria-label", "Model ID for " + entry.label);
                const firstModel = chosenBk && Array.isArray(chosenBk.models) && chosenBk.models[0] ? chosenBk.models[0].id : "default";
                modelInput.value = currentRoute.model || firstModel;

                const syncTarget = () => {
                  const updated = {
                    kind: "url",
                    backend: bkSelect.value,
                    model: modelInput.value.trim() || "default",
                  };
                  if (entry.isDefault) draftRoutes.default = updated;
                  else draftRoutes.functions[entry.id] = updated;
                  routesDirty = true;
                  $("save-routes-btn").hidden = false;
                };

                bkSelect.addEventListener("change", () => {
                  const nextBk = backends.find((b) => b.id === bkSelect.value);
                  if (nextBk && Array.isArray(nextBk.models) && nextBk.models[0]) {
                    modelInput.value = nextBk.models[0].id;
                  }
                  syncTarget();
                });
                modelInput.addEventListener("input", syncTarget);

                targetWrap.appendChild(bkSelect);
                targetWrap.appendChild(modelInput);
              } else {
                const note = document.createElement("span");
                note.className = "item-sub";
                note.textContent = "Local engine or best local server";
                targetWrap.appendChild(note);
              }

              modeSelect.addEventListener("change", () => {
                if (modeSelect.value === "auto") {
                  if (entry.isDefault) draftRoutes.default = { kind: "auto" };
                  else delete draftRoutes.functions[entry.id];
                } else {
                  const firstBk = backends[0];
                  const firstModel = firstBk && Array.isArray(firstBk.models) && firstBk.models[0] ? firstBk.models[0].id : "default";
                  const assigned = {
                    kind: "url",
                    backend: firstBk ? firstBk.id : "",
                    model: firstModel,
                  };
                  if (entry.isDefault) draftRoutes.default = assigned;
                  else draftRoutes.functions[entry.id] = assigned;
                }
                routesDirty = true;
                renderBackendsAndRoutes(state);
              });

              tdTarget.appendChild(targetWrap);
              tr.appendChild(tdTarget);
              tbody.appendChild(tr);
            });
          }

          function packTotalBytes(pack) {
            if (pack.state === "installing" && pack.install && typeof pack.install.bytesTotal === "number" && pack.install.bytesTotal > 0) {
              return pack.install.bytesTotal;
            }
            if (typeof pack.totalBytes === "number" && pack.totalBytes > 0) {
              return pack.totalBytes;
            }
            if (pack.install && typeof pack.install.bytesTotal === "number" && pack.install.bytesTotal > 0) {
              return pack.install.bytesTotal;
            }
            if (Array.isArray(pack.versions) && pack.versions.length > 0) {
              const activeVer = pack.active
                ? pack.versions.find((v) => v && v.version === pack.active)
                : null;
              const chosen = activeVer || pack.versions[pack.versions.length - 1];
              if (chosen && typeof chosen.bytes === "number" && chosen.bytes > 0) return chosen.bytes;
              if (chosen && typeof chosen.totalBytes === "number" && chosen.totalBytes > 0) return chosen.totalBytes;
            }
            return 0;
          }

          function packCategoryLabel(category) {
            const found = CATEGORIES.find((c) => c.id === category);
            return found ? found.label : "Reference & Data";
          }

          function packTitleForSort(pack) {
            return String(pack.displayTitle || pack.title || pack.id || "");
          }

          function comparePacks(a, b, sortMode) {
            const titleCmp = packTitleForSort(a).localeCompare(packTitleForSort(b), undefined, { sensitivity: "base", numeric: true });
            if (sortMode === "size-desc") {
              const diff = packTotalBytes(b) - packTotalBytes(a);
              return diff !== 0 ? diff : titleCmp;
            }
            if (sortMode === "size-asc") {
              const diff = packTotalBytes(a) - packTotalBytes(b);
              return diff !== 0 ? diff : titleCmp;
            }
            return titleCmp;
          }

          function matchesAppScope(pack, scope, otherApp) {
            if (scope === "your-apps") return pack.isForInstalledApp !== false;
            if (scope === "shared") return Boolean(pack.isSharedCore);
            if (scope === "all") {
              if (!otherApp) return true;
              return Array.isArray(pack.usedBy) && pack.usedBy.some((a) => String(a).toLowerCase() === otherApp);
            }
            if (scope.startsWith("app:")) {
              const targetApp = scope.slice(4).toLowerCase();
              return Array.isArray(pack.usedBy) && pack.usedBy.some((a) => String(a).toLowerCase() === targetApp);
            }
            return true;
          }

          function matchesStatusFilter(pack) {
            if (activeStatus === "all") return true;
            if (activeStatus === "installed") return pack.state === "installed";
            if (activeStatus === "installing") return pack.state === "installing";
            if (activeStatus === "needs-acceptance") return pack.state === "needs-acceptance";
            if (activeStatus === "available") return pack.state === "not-installed";
            return true;
          }

          function matchesSearchFilter(pack) {
            if (!searchQuery) return true;
            const q = searchQuery.toLowerCase();
            const usedBy = Array.isArray(pack.usedBy) ? pack.usedBy : [];
            const hay = [
              pack.displayTitle || "",
              pack.title || "",
              pack.id || "",
              pack.description || "",
              pack.categoryLabel || "",
              pack.category || "",
              pack.kind || "",
              pack.publisher || "",
              (pack.license && pack.license.spdx) || "",
              ...usedBy,
              ...usedBy.map(appLabel),
            ].join(" ").toLowerCase();
            return hay.includes(q);
          }

          function matchesSecondaryFilters(pack) {
            if (activeCategory !== "all" && (pack.category || "vision") !== activeCategory) {
              return false;
            }
            if (!matchesStatusFilter(pack)) {
              return false;
            }
            return matchesSearchFilter(pack);
          }

          function buildPackCard(pack) {
            const card = document.createElement("div");
            card.className = "pack-card";

            const top = document.createElement("div");
            top.className = "item-main";

            const titleRow = document.createElement("div");
            titleRow.className = "item-title-row";
            const title = document.createElement("span");
            title.className = "item-title";
            title.textContent = pack.displayTitle || pack.title || pack.id;
            titleRow.appendChild(title);

            const stateMap = {
              "installed": ["Installed", "state-pill state-ready"],
              "installing": ["Installing", "state-pill state-running"],
              "needs-acceptance": ["Needs license", "state-pill state-paused"],
              "refused": ["Unavailable", "state-pill state-error"],
              "not-installed": ["Available", "meta-pill"],
            };
            const [stText, stCls] = stateMap[pack.state] || [pack.state, "meta-pill"];
            titleRow.appendChild(makePill(stText, stCls));
            top.appendChild(titleRow);

            if (pack.description) {
              const desc = document.createElement("p");
              desc.className = "pack-desc";
              desc.textContent = pack.description;
              top.appendChild(desc);
            }

            const tags = document.createElement("div");
            tags.className = "pack-tags";
            tags.appendChild(makePill(pack.categoryLabel || packCategoryLabel(pack.category), "tag-pill tag-pill-cat"));
            if (pack.isSharedCore) {
              tags.appendChild(makePill("Shared core", "tag-pill tag-pill-app"));
            }
            const usedBy = Array.isArray(pack.usedBy) ? pack.usedBy : [];
            usedBy.slice(0, 3).forEach((app) => {
              tags.appendChild(makePill(appLabel(app), "tag-pill"));
            });
            top.appendChild(tags);

            const meta = document.createElement("div");
            meta.className = "pack-meta";
            const bytesLabel = formatBytes(packTotalBytes(pack));
            const spdx = pack.license && pack.license.spdx ? pack.license.spdx : "open";
            const metaParts = [bytesLabel];
            if (pack.publisher && !(pack.description || "").toLowerCase().includes(String(pack.publisher).toLowerCase())) {
              metaParts.push(pack.publisher);
            }
            metaParts.push("License: " + spdx);
            meta.textContent = metaParts.join(" · ");
            top.appendChild(meta);

            if (pack.state === "installing" && pack.install) {
              const prog = document.createElement("progress");
              prog.className = "pack-progress top-gap";
              const total = pack.install.bytesTotal || 0;
              const done = pack.install.bytesDone || 0;
              if (total > 0) {
                prog.max = 100;
                prog.value = Math.min(100, Math.round((done / total) * 100));
              }
              top.appendChild(prog);

              const pText = document.createElement("div");
              pText.className = "item-sub";
              pText.textContent = total > 0
                ? (formatBytes(done) + " of " + formatBytes(total) + " (" + (pack.install.phase || "downloading") + ")")
                : (pack.install.phase || "downloading");
              top.appendChild(pText);
            } else if (pack.install && pack.install.phase === "failed" && pack.install.error) {
              const errText = document.createElement("div");
              errText.className = "warning-text";
              errText.textContent = pack.install.error.message || "Last install stopped.";
              top.appendChild(errText);
            }

            card.appendChild(top);

            const actions = document.createElement("div");
            actions.className = "btn-row";

            if (pack.state === "needs-acceptance") {
              const reviewBtn = document.createElement("button");
              reviewBtn.type = "button";
              reviewBtn.className = "btn btn-primary btn-sm";
              reviewBtn.textContent = "Review license\u2026";
              reviewBtn.addEventListener("click", () => openLicenseModal(pack));
              actions.appendChild(reviewBtn);
            } else if (pack.state === "installing") {
              const cancelBtn = document.createElement("button");
              cancelBtn.type = "button";
              cancelBtn.className = "btn btn-secondary btn-sm";
              cancelBtn.textContent = "Cancel";
              cancelBtn.addEventListener("click", async () => {
                try {
                  await api("/v1/packs/" + encodeURIComponent(pack.id) + "/cancel", { method: "POST" });
                  showToast("Stopped download for " + (pack.displayTitle || pack.title || pack.id) + ".");
                  await refreshAll();
                } catch (err) {
                  showToast(err.message, true);
                }
              });
              actions.appendChild(cancelBtn);
            } else if (pack.state === "installed") {
              const removeBtn = document.createElement("button");
              removeBtn.type = "button";
              removeBtn.className = "btn btn-danger btn-sm";
              removeBtn.textContent = "Remove";
              removeBtn.addEventListener("click", async () => {
                try {
                  await api("/v1/packs/" + encodeURIComponent(pack.id), { method: "DELETE" });
                  showToast("Removed " + (pack.displayTitle || pack.title || pack.id) + ".");
                  await refreshAll();
                } catch (err) {
                  showToast(err.message, true);
                }
              });
              actions.appendChild(removeBtn);
            } else if (pack.state === "not-installed") {
              const installBtn = document.createElement("button");
              installBtn.type = "button";
              installBtn.className = "btn btn-primary btn-sm";
              installBtn.textContent = "Install";
              installBtn.addEventListener("click", async () => {
                try {
                  await api("/v1/packs/" + encodeURIComponent(pack.id) + "/install", { method: "POST", body: {} });
                  showToast("Started download for " + (pack.displayTitle || pack.title || pack.id) + ".");
                  await refreshAll();
                } catch (err) {
                  showToast(err.message, true);
                }
              });
              actions.appendChild(installBtn);
            }

            card.appendChild(actions);
            return card;
          }

          function renderPackGroup(container, groupKey, title, items, trackToggle) {
            if (!items || items.length === 0) return;
            const sorted = items.slice().sort((a, b) => comparePacks(a, b, "name-asc"));
            const groupEl = document.createElement("details");
            groupEl.className = "pack-group";
            groupEl.open = !collapsedGroups.has(groupKey);
            groupEl.addEventListener("toggle", () => {
              if (groupEl.open) collapsedGroups.delete(groupKey);
              else collapsedGroups.add(groupKey);
              updateToggleGroupsButton();
            });
            if (trackToggle) renderedGroupKeys.push(groupKey);

            const head = document.createElement("summary");
            head.className = "pack-group-head";

            const headLeft = document.createElement("span");
            headLeft.className = "pack-group-head-left";
            const chevron = document.createElement("span");
            chevron.className = "pack-group-chevron";
            chevron.setAttribute("aria-hidden", "true");
            headLeft.appendChild(chevron);

            const heading = document.createElement("span");
            heading.className = "pack-group-title";
            heading.textContent = title;
            headLeft.appendChild(heading);
            head.appendChild(headLeft);

            const installed = sorted.filter((p) => p.state === "installed");
            const installedBytes = installed.reduce((sum, p) => sum + packTotalBytes(p), 0);
            const countText = installed.length === sorted.length
              ? (sorted.length + " installed")
              : (installed.length + " of " + sorted.length + " installed");
            const stats = document.createElement("span");
            stats.className = "pack-group-stats";
            stats.textContent = countText + (installedBytes > 0 ? (" · " + formatBytes(installedBytes)) : "");
            head.appendChild(stats);

            groupEl.appendChild(head);

            const grid = document.createElement("div");
            grid.className = "pack-grid";
            sorted.forEach((pack) => grid.appendChild(buildPackCard(pack)));
            groupEl.appendChild(grid);

            container.appendChild(groupEl);
          }

          function renderFlatPackGrid(container, items, sortMode) {
            const sorted = items.slice().sort((a, b) => comparePacks(a, b, sortMode));
            const grid = document.createElement("div");
            grid.className = "pack-grid";
            sorted.forEach((pack) => grid.appendChild(buildPackCard(pack)));
            container.appendChild(grid);
          }

          function updateToggleGroupsButton() {
            const btn = $("pack-toggle-groups-btn");
            if (!btn) return;
            if (activeSort !== "category" || renderedGroupKeys.length < 2) {
              btn.hidden = true;
              return;
            }
            btn.hidden = false;
            const allCollapsed = renderedGroupKeys.every((key) => collapsedGroups.has(key));
            btn.textContent = allCollapsed ? "Expand all" : "Collapse all";
          }

          function updateStatusOptionCounts(scopePacks) {
            const sel = $("pack-status-select");
            if (!sel) return;
            const counts = {
              all: scopePacks.length,
              installed: scopePacks.filter((p) => p.state === "installed").length,
              installing: scopePacks.filter((p) => p.state === "installing").length,
              "needs-acceptance": scopePacks.filter((p) => p.state === "needs-acceptance").length,
              available: scopePacks.filter((p) => p.state === "not-installed").length,
            };
            const labels = {
              all: "All statuses",
              installed: "Installed",
              installing: "Installing",
              "needs-acceptance": "Needs license",
              available: "Available",
            };
            Array.from(sel.options).forEach((opt) => {
              const base = labels[opt.value] || opt.value;
              const n = counts[opt.value];
              opt.textContent = typeof n === "number" ? (base + " (" + n + ")") : base;
            });
          }

          function renderPackFilters(data, packs) {
            const apps = Array.isArray(data.apps) ? data.apps : [];
            const installedApps = apps.filter((a) => a && a.installed);
            const otherApps = apps.filter((a) => a && !a.installed);

            const yourAppsCount = packs.filter((p) => p.isForInstalledApp !== false).length;
            const sharedCount = packs.filter((p) => Boolean(p.isSharedCore)).length;

            const tabs = [
              { id: "your-apps", label: "Your apps", count: yourAppsCount },
            ];
            installedApps.forEach((app) => {
              const idLower = String(app.id || "").toLowerCase();
              const count = packs.filter((p) => Array.isArray(p.usedBy) && p.usedBy.some((u) => String(u).toLowerCase() === idLower)).length;
              tabs.push({ id: "app:" + app.id, label: app.label || appLabel(app.id), count });
            });
            tabs.push({ id: "shared", label: "Shared", count: sharedCount });
            tabs.push({ id: "all", label: "All apps", count: packs.length });

            if (!tabs.some((t) => t.id === activeAppScope)) {
              activeAppScope = "your-apps";
            }
            if (activeAppScope !== "all") {
              activeOtherApp = "";
            }

            const tabWrap = $("pack-app-tabs");
            clearChildren(tabWrap);
            tabs.forEach((tab) => {
              const btn = document.createElement("button");
              btn.type = "button";
              btn.className = "app-tab" + (activeAppScope === tab.id ? " is-active" : "");
              btn.setAttribute("role", "tab");
              btn.setAttribute("aria-selected", activeAppScope === tab.id ? "true" : "false");
              const lbl = document.createElement("span");
              lbl.textContent = tab.label;
              const cnt = document.createElement("span");
              cnt.className = "tab-count";
              cnt.textContent = String(tab.count);
              btn.appendChild(lbl);
              btn.appendChild(cnt);
              btn.addEventListener("click", () => {
                activeAppScope = tab.id;
                if (tab.id !== "all") activeOtherApp = "";
                renderPacks(state);
              });
              tabWrap.appendChild(btn);
            });

            // Quiet secondary app filter pills for non-installed apps when viewing All apps
            const otherBar = $("pack-other-app-bar");
            const otherWrap = $("pack-other-app-pills");
            clearChildren(otherWrap);
            const otherAppsWithPacks = otherApps
              .map((app) => {
                const idLower = String(app.id || "").toLowerCase();
                const count = packs.filter((p) => Array.isArray(p.usedBy) && p.usedBy.some((u) => String(u).toLowerCase() === idLower)).length;
                return { id: idLower, label: app.label || appLabel(app.id), count };
              })
              .filter((app) => app.count > 0);

            if (activeAppScope === "all" && otherAppsWithPacks.length > 0) {
              otherBar.hidden = false;
              const makeOtherPill = (id, label, count) => {
                const btn = document.createElement("button");
                btn.type = "button";
                const active = activeOtherApp === id;
                btn.className = "cat-pill" + (active ? " is-active" : "");
                btn.setAttribute("aria-pressed", active ? "true" : "false");
                const lbl = document.createElement("span");
                lbl.textContent = label;
                const cnt = document.createElement("span");
                cnt.className = "pill-count";
                cnt.textContent = "(" + count + ")";
                btn.appendChild(lbl);
                btn.appendChild(cnt);
                btn.addEventListener("click", () => {
                  activeOtherApp = active ? "" : id;
                  renderPacks(state);
                });
                return btn;
              };
              otherWrap.appendChild(makeOtherPill("", "All apps", packs.length));
              otherAppsWithPacks.forEach((app) => {
                otherWrap.appendChild(makeOtherPill(app.id, app.label, app.count));
              });
            } else {
              otherBar.hidden = true;
              activeOtherApp = "";
            }

            // Compute active app scope packs to drive dynamic category pills & status counts
            const scopePacks = packs.filter((p) => matchesAppScope(p, activeAppScope, activeOtherApp));
            updateStatusOptionCounts(scopePacks);

            const catCounts = new Map();
            scopePacks.forEach((p) => {
              const key = CATEGORIES.some((c) => c.id !== "all" && c.id === p.category) ? p.category : "reference-data";
              catCounts.set(key, (catCounts.get(key) || 0) + 1);
            });

            if (activeCategory !== "all" && !(catCounts.get(activeCategory) > 0)) {
              activeCategory = "all";
            }

            const catWrap = $("pack-category-pills");
            clearChildren(catWrap);
            CATEGORIES.forEach((cat) => {
              const count = cat.id === "all" ? scopePacks.length : (catCounts.get(cat.id) || 0);
              if (cat.id !== "all" && count === 0) return;

              const btn = document.createElement("button");
              btn.type = "button";
              btn.className = "cat-pill" + (activeCategory === cat.id ? " is-active" : "");
              btn.setAttribute("aria-pressed", activeCategory === cat.id ? "true" : "false");
              const lbl = document.createElement("span");
              lbl.textContent = cat.label;
              const cnt = document.createElement("span");
              cnt.className = "pill-count";
              cnt.textContent = "(" + count + ")";
              btn.appendChild(lbl);
              btn.appendChild(cnt);
              btn.addEventListener("click", () => {
                activeCategory = cat.id;
                renderPacks(state);
              });
              catWrap.appendChild(btn);
            });

            return scopePacks;
          }

          async function openLicenseModal(pack) {
            activeLicensePack = pack;
            $("license-modal-title").textContent = "License: " + (pack.displayTitle || pack.title || pack.id);
            const lic = pack.license || {};
            $("license-modal-meta").textContent = "SPDX: " + (lic.spdx || "custom") + " · Commercial use: " + (lic.commercial || "review");
            $("license-modal-text").textContent = "Loading license text\u2026";
            $("license-accept-btn").disabled = true;
            $("license-modal").hidden = false;
            $("license-close-btn").focus();

            try {
              const res = await api("/v1/packs/" + encodeURIComponent(pack.id) + "/license");
              const sha = res.headers.get("Minnex-Text-Sha256") || (pack.acceptance && pack.acceptance.textSha256) || "";
              activeLicensePack = Object.assign({}, pack, { resolvedSha256: sha });
              $("license-modal-text").textContent = typeof res.payload === "string" ? res.payload : JSON.stringify(res.payload, null, 2);
              $("license-accept-btn").disabled = !sha;
            } catch (err) {
              $("license-modal-text").textContent = "Could not load license text: " + err.message;
            }
          }

          function closeLicenseModal() {
            $("license-modal").hidden = true;
            activeLicensePack = null;
          }

          let activePrunePlan = null;

          function renderPruneBanner(plan) {
            const banner = $("prune-banner");
            if (!plan || !(plan.reclaimableBytes > 0)) {
              banner.hidden = true;
              activePrunePlan = null;
              return;
            }
            const superseded = Array.isArray(plan.supersededVersions) ? plan.supersededVersions : [];
            const unused = Array.isArray(plan.unusedPacks) ? plan.unusedPacks : [];
            const count = superseded.length + unused.length;
            if (count === 0) {
              banner.hidden = true;
              activePrunePlan = null;
              return;
            }
            activePrunePlan = plan;
            const noun = count === 1 ? "version" : "versions";
            $("prune-banner-text").textContent = "Reclaim " + formatBytes(plan.reclaimableBytes) + " from " + count + " old or unused model " + noun;
            banner.hidden = false;
          }

          function renderPruneModalContent() {
            const plan = activePrunePlan;
            const list = $("prune-modal-list");
            clearChildren(list);
            if (!plan) return;
            const superseded = Array.isArray(plan.supersededVersions) ? plan.supersededVersions : [];
            const unused = Array.isArray(plan.unusedPacks) ? plan.unusedPacks : [];
            const includeUnused = $("prune-include-unused-checkbox").checked;
            const items = includeUnused ? superseded.concat(unused) : superseded;
            const selectedBytes = items.reduce((sum, item) => sum + (item.bytes || 0), 0);

            $("prune-include-unused-wrap").hidden = unused.length === 0;
            $("prune-modal-summary").textContent = items.length === 0
              ? "Select unused packs below to remove them, or cancel to keep everything."
              : "This will permanently delete " + items.length + " " + (items.length === 1 ? "folder" : "folders") + " (" + formatBytes(selectedBytes) + "). Active and shared models are never removed.";
            $("prune-confirm-btn").disabled = items.length === 0;

            if (items.length === 0) {
              const empty = document.createElement("div");
              empty.className = "muted";
              empty.textContent = "No superseded model versions selected.";
              list.appendChild(empty);
              return;
            }

            items.forEach((item) => {
              const row = document.createElement("div");
              row.className = "prune-row";
              const meta = document.createElement("div");
              meta.className = "prune-row-meta";
              const title = document.createElement("span");
              title.className = "prune-row-title";
              title.textContent = item.id + " (" + item.version + ")";
              const reason = document.createElement("span");
              reason.className = "prune-row-reason";
              reason.textContent = item.reason === "unused" ? "Unused pack (app not installed)" : "Superseded version";
              meta.appendChild(title);
              meta.appendChild(reason);
              const size = document.createElement("span");
              size.className = "prune-row-size";
              size.textContent = formatBytes(item.bytes || 0);
              row.appendChild(meta);
              row.appendChild(size);
              list.appendChild(row);
            });
          }

          async function openPruneModal() {
            try {
              const res = await api("/v1/packs/prune");
              activePrunePlan = res.payload;
              const superseded = Array.isArray(activePrunePlan && activePrunePlan.supersededVersions) ? activePrunePlan.supersededVersions : [];
              const unused = Array.isArray(activePrunePlan && activePrunePlan.unusedPacks) ? activePrunePlan.unusedPacks : [];
              $("prune-include-unused-checkbox").checked = superseded.length === 0 && unused.length > 0;
              renderPruneModalContent();
              $("prune-modal").hidden = false;
            } catch (err) {
              showToast(err.message, true);
            }
          }

          function closePruneModal() {
            $("prune-modal").hidden = true;
          }

          function renderPacks(data) {
            const packs = Array.isArray(data.packs) ? data.packs : [];
            const loc = data.packLocation || {};
            renderPruneBanner(data.prunePlan || null);
            $("pack-location-path").textContent = loc.path || "Default pack folder";
            const warnEl = $("pack-location-warning");
            const warnText = loc.warning && (loc.warning.text || loc.warning.message);
            if (warnText) {
              warnEl.textContent = warnText;
              warnEl.hidden = false;
            } else if (loc.move && loc.move.phase && loc.move.phase !== "done") {
              warnEl.textContent = "Pack folder move status: " + loc.move.phase;
              warnEl.hidden = false;
            } else {
              warnEl.hidden = true;
            }
            $("move-packs-open-btn").disabled = loc.source === "variable";
            $("move-packs-open-btn").title = loc.source === "variable"
              ? "Folder path is pinned by an environment variable."
              : "Move pack storage to another folder";

            const totalInstalled = packs.filter((p) => p.state === "installed");
            const totalBytes = totalInstalled.reduce((sum, p) => sum + packTotalBytes(p), 0);
            $("packs-summary-pill").textContent = totalInstalled.length + " of " + packs.length + " installed"
              + (totalBytes > 0 ? (" · " + formatBytes(totalBytes)) : "");

            const scopePacks = renderPackFilters(data, packs);
            const primaryFiltered = scopePacks.filter(matchesSecondaryFilters);
            const groupsContainer = $("packs-groups");
            const otherShelf = $("other-apps-shelf");
            const otherContainer = $("other-apps-groups");
            clearChildren(groupsContainer);
            clearChildren(otherContainer);
            renderedGroupKeys = [];

            const categoryOrder = ["vision", "maps-places", "books-texts", "reference-data", "speech-audio", "text-search"];
            const renderCollection = (items, target, keyPrefix, trackToggle) => {
              if (activeSort !== "category") {
                renderFlatPackGrid(target, items, activeSort);
                return;
              }
              const map = new Map();
              items.forEach((p) => {
                const key = categoryOrder.includes(p.category) ? p.category : "reference-data";
                if (!map.has(key)) map.set(key, []);
                map.get(key).push(p);
              });
              categoryOrder.forEach((key) => {
                const bucket = map.get(key);
                if (bucket && bucket.length > 0) {
                  renderPackGroup(target, keyPrefix + ":" + key, packCategoryLabel(key), bucket, trackToggle);
                }
              });
            };

            // Active filter summary & one-click Reset filters
            const resultsBar = $("pack-results-bar");
            const summaryEl = $("pack-filter-summary");
            const resetBtn = $("pack-reset-filters-btn");
            const hasActiveFilter = activeAppScope !== "your-apps"
              || activeOtherApp !== ""
              || activeCategory !== "all"
              || activeStatus !== "all"
              || activeSort !== "category"
              || searchQuery.length > 0;
            if (packs.length > 0) {
              resultsBar.hidden = false;
              const shownInstalledBytes = primaryFiltered
                .filter((p) => p.state === "installed")
                .reduce((sum, p) => sum + packTotalBytes(p), 0);
              summaryEl.textContent = "Showing " + primaryFiltered.length + " of " + scopePacks.length + " "
                + (scopePacks.length === 1 ? "pack" : "packs")
                + " (" + formatBytes(shownInstalledBytes) + " installed)";
              resetBtn.hidden = !hasActiveFilter;
            } else {
              resultsBar.hidden = true;
              resetBtn.hidden = true;
            }

            if (primaryFiltered.length === 0) {
              const empty = document.createElement("div");
              empty.className = "empty-state";
              if (activeAppScope === "shared") {
                empty.textContent = "No shared core packs match your current filters.";
              } else if (activeAppScope.startsWith("app:")) {
                const targetApp = activeAppScope.slice(4);
                empty.textContent = hasActiveFilter
                  ? "No " + appLabel(targetApp) + " packs match your current filters."
                  : "No packs are currently assigned to " + appLabel(targetApp) + ".";
              } else {
                empty.textContent = "No packs match your current filters.";
              }
              groupsContainer.appendChild(empty);
            } else {
              renderCollection(primaryFiltered, groupsContainer, activeAppScope, true);
            }

            updateToggleGroupsButton();

            if (activeAppScope === "your-apps") {
              const optionalOther = packs.filter((p) => p.isForInstalledApp === false && matchesSecondaryFilters(p));
              if (optionalOther.length > 0) {
                otherShelf.hidden = false;
                $("other-apps-meta").textContent = optionalOther.length + " optional "
                  + (optionalOther.length === 1 ? "pack" : "packs") + " for apps not installed on this computer.";
                renderCollection(optionalOther, otherContainer, "other-apps", false);
              } else {
                otherShelf.hidden = true;
              }
            } else {
              otherShelf.hidden = true;
            }
          }

          async function refreshAll() {
            const res = await api("/v1/dashboard");
            state = res.payload;
            renderOverviewAndComputers(state);
            renderPairAndDevices(state);
            renderBackendsAndRoutes(state);
            renderPacks(state);
          }

          function wireEvents() {
            $("refresh-now-btn").addEventListener("click", () => {
              refreshAll().then(() => showToast("Refreshed Node status.")).catch((e) => showToast(e.message, true));
            });

            // Pack filters & sorting
            $("pack-status-select").addEventListener("change", (e) => {
              activeStatus = e.target.value || "all";
              if (state) renderPacks(state);
            });
            $("pack-sort-select").addEventListener("change", (e) => {
              activeSort = e.target.value || "category";
              if (state) renderPacks(state);
            });
            $("pack-search-input").addEventListener("input", (e) => {
              searchQuery = e.target.value.trim();
              if (state) renderPacks(state);
            });
            $("pack-reset-filters-btn").addEventListener("click", () => {
              activeAppScope = "your-apps";
              activeOtherApp = "";
              activeCategory = "all";
              activeStatus = "all";
              activeSort = "category";
              searchQuery = "";
              $("pack-status-select").value = "all";
              $("pack-sort-select").value = "category";
              $("pack-search-input").value = "";
              if (state) renderPacks(state);
            });
            $("pack-toggle-groups-btn").addEventListener("click", () => {
              const allCollapsed = renderedGroupKeys.length > 0 && renderedGroupKeys.every((k) => collapsedGroups.has(k));
              renderedGroupKeys.forEach((k) => {
                if (allCollapsed) collapsedGroups.delete(k);
                else collapsedGroups.add(k);
              });
              if (state) renderPacks(state);
            });
            $("other-apps-shelf").addEventListener("toggle", (e) => {
              $("other-apps-toggle-label").textContent = e.target.open ? "Hide optional packs" : "Show optional packs";
            });

            // Rename computer
            $("rename-open-btn").addEventListener("click", () => {
              $("rename-form").hidden = false;
              $("computer-name-input").focus();
            });
            $("rename-cancel-btn").addEventListener("click", () => {
              $("rename-form").hidden = true;
            });
            $("rename-form").addEventListener("submit", async (e) => {
              e.preventDefault();
              const name = $("computer-name-input").value.trim();
              if (!name) return;
              try {
                await api("/v1/network/computer-name", { method: "PUT", body: { computerName: name } });
                $("rename-form").hidden = true;
                showToast("Saved computer name: " + name + ".");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });

            // Pause & Resume
            $("pause-1h-btn").addEventListener("click", async () => {
              try {
                await api("/v1/controls/pause", { method: "POST", body: { durationMinutes: 60 } });
                showToast("Paused AI jobs for 1 hour.");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });
            $("pause-indef-btn").addEventListener("click", async () => {
              try {
                await api("/v1/controls/pause", { method: "POST", body: { untilResumed: true } });
                showToast("Paused AI jobs until resumed.");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });
            $("resume-btn").addEventListener("click", async () => {
              try {
                await api("/v1/controls/resume", { method: "POST", body: {} });
                showToast("Resumed AI jobs.");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });

            // Switches
            $("sw-remote-compute").addEventListener("change", async (e) => {
              const enabled = e.target.checked;
              try {
                await api("/v1/controls/remote-compute", { method: "PUT", body: { enabled } });
                showToast(enabled ? "Enabled remote AI compute for paired devices." : "Disabled remote AI compute.");
                await refreshAll();
              } catch (err) {
                e.target.checked = !enabled;
                showToast(err.message, true);
              }
            });

            $("sw-autostart").addEventListener("change", async (e) => {
              const enabled = e.target.checked;
              try {
                await api("/v1/controls/autostart", { method: "PUT", body: { enabled } });
                showToast(enabled ? "Enabled sign-in autostart." : "Disabled sign-in autostart.");
                await refreshAll();
              } catch (err) {
                e.target.checked = !enabled;
                showToast(err.message, true);
              }
            });

            $("sw-tray").addEventListener("change", async (e) => {
              const enabled = e.target.checked;
              try {
                await api("/v1/tray", { method: "PUT", body: { enabled } });
                showToast(enabled ? "System tray icon enabled." : "System tray icon hidden.");
                await refreshAll();
              } catch (err) {
                e.target.checked = !enabled;
                showToast(err.message, true);
              }
            });

            $("sw-network-enabled").addEventListener("change", async (e) => {
              const enabled = e.target.checked;
              try {
                await api("/v1/network/settings", { method: "PUT", body: { enabled } });
                showToast(enabled ? "Local HTTPS network listener enabled." : "Local HTTPS network listener stopped.");
                await refreshAll();
              } catch (err) {
                e.target.checked = !enabled;
                showToast(err.message, true);
              }
            });

            // Add computer (pair another compute Node)
            $("pair-peer-open-btn").addEventListener("click", () => {
              $("pair-peer-form").hidden = false;
              $("peer-url-input").focus();
            });
            $("pair-peer-cancel-btn").addEventListener("click", () => {
              $("pair-peer-form").hidden = true;
            });
            $("pair-peer-form").addEventListener("submit", async (e) => {
              e.preventDefault();
              try {
                await api("/v1/pool/pair", {
                  method: "POST",
                  body: {
                    pairUrl: $("peer-url-input").value.trim(),
                    code: $("peer-code-input").value.trim() || null,
                    name: $("peer-name-input").value.trim() || null,
                  },
                });
                $("pair-peer-form").reset();
                $("pair-peer-form").hidden = true;
                showToast("Paired computer and added it to your pool.");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });

            // Pair a computer or app
            $("start-pairing-btn").addEventListener("click", async () => {
              try {
                await api("/v1/network/pair", { method: "POST", body: {} });
                showToast("Opened 10-minute pairing window.");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });
            $("stop-pairing-btn").addEventListener("click", async () => {
              try {
                await api("/v1/network/pair", { method: "DELETE" });
                showToast("Closed pairing window.");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });
            $("copy-code-btn").addEventListener("click", async () => {
              const code = $("pair-code-text").textContent || "";
              try {
                await navigator.clipboard.writeText(code);
                showToast("Copied pairing code " + code + ".");
              } catch (_) {
                showToast("Pairing code: " + code);
              }
            });
            $("copy-url-btn").addEventListener("click", async () => {
              const url = $("pair-url-text").textContent || "";
              try {
                await navigator.clipboard.writeText(url);
                showToast("Copied pairing link.");
              } catch (_) {
                showToast(url);
              }
            });

            // Discover & Add backends
            $("discover-backends-btn").addEventListener("click", async () => {
              const btn = $("discover-backends-btn");
              btn.disabled = true;
              try {
                const res = await api("/v1/backends/discover", { method: "POST", body: {} });
                const items = (res.payload && res.payload.items) || [];
                const panel = $("discovered-panel");
                const list = $("discovered-list");
                clearChildren(list);
                panel.hidden = false;

                if (items.length === 0) {
                  const empty = document.createElement("div");
                  empty.className = "empty-state";
                  empty.textContent = "No local model servers answered on ports 11434, 1234, 8080, or 8000.";
                  list.appendChild(empty);
                } else {
                  items.forEach((disc) => {
                    const row = document.createElement("div");
                    row.className = "list-item";
                    const main = document.createElement("div");
                    main.className = "item-main";
                    const title = document.createElement("span");
                    title.className = "item-title mono-text";
                    title.textContent = disc.url;
                    main.appendChild(title);
                    const modelCount = Array.isArray(disc.models) ? disc.models.length : 0;
                    const sub = document.createElement("span");
                    sub.className = "item-sub";
                    sub.textContent = modelCount + " detected " + (modelCount === 1 ? "model" : "models");
                    main.appendChild(sub);
                    row.appendChild(main);

                    const addBtn = document.createElement("button");
                    addBtn.type = "button";
                    addBtn.className = "btn btn-primary btn-sm";
                    addBtn.textContent = "Add";
                    addBtn.addEventListener("click", async () => {
                      try {
                        await api("/v1/backends", {
                          method: "POST",
                          body: { url: disc.url, type: "openai" },
                        });
                        showToast("Added local server " + disc.url + ".");
                        await refreshAll();
                      } catch (err) {
                        showToast(err.message, true);
                      }
                    });
                    row.appendChild(addBtn);
                    list.appendChild(row);
                  });
                }
              } catch (err) {
                showToast(err.message, true);
              } finally {
                btn.disabled = false;
              }
            });
            $("discovered-close-btn").addEventListener("click", () => {
              $("discovered-panel").hidden = true;
            });

            $("add-backend-open-btn").addEventListener("click", () => {
              $("add-backend-form").hidden = false;
              $("backend-url-input").focus();
            });
            $("add-backend-cancel-btn").addEventListener("click", () => {
              $("add-backend-form").hidden = true;
            });
            $("add-backend-form").addEventListener("submit", async (e) => {
              e.preventDefault();
              const rawConc = $("backend-concurrency-input").value.trim();
              const conc = rawConc ? parseInt(rawConc, 10) : null;
              const body = {
                url: $("backend-url-input").value.trim(),
                type: $("backend-type-select").value || "openai",
                label: $("backend-label-input").value.trim() || null,
                apiKey: $("backend-key-input").value || null,
                concurrency: Number.isFinite(conc) && conc >= 1 ? conc : null,
              };
              try {
                const res = await api("/v1/backends", { method: "POST", body });
                $("add-backend-form").reset();
                $("add-backend-form").hidden = true;
                const warn = res.payload && res.payload.warning ? (" " + res.payload.warning) : "";
                showToast("Added model server." + warn);
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });

            $("save-routes-btn").addEventListener("click", async () => {
              if (!draftRoutes) return;
              try {
                await api("/v1/routes", { method: "PUT", body: draftRoutes });
                routesDirty = false;
                $("save-routes-btn").hidden = true;
                showToast("Saved function routes.");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });

            // Move pack storage folder
            $("move-packs-open-btn").addEventListener("click", () => {
              $("move-packs-form").hidden = false;
              $("move-packs-input").value = (state && state.packLocation && state.packLocation.path) || "";
              $("move-packs-input").focus();
            });
            $("move-packs-cancel-btn").addEventListener("click", () => {
              $("move-packs-form").hidden = true;
            });
            $("move-packs-form").addEventListener("submit", async (e) => {
              e.preventDefault();
              const targetPath = $("move-packs-input").value.trim();
              if (!targetPath) return;
              try {
                await api("/v1/packs/location", { method: "PUT", body: { path: targetPath } });
                $("move-packs-form").hidden = true;
                showToast("Started moving pack folder to " + targetPath + ".");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });

            // License modal actions
            $("license-close-btn").addEventListener("click", closeLicenseModal);
            $("license-cancel-btn").addEventListener("click", closeLicenseModal);
            $("license-modal").addEventListener("click", (e) => {
              if (e.target === $("license-modal")) closeLicenseModal();
            });
            document.addEventListener("keydown", (e) => {
              if (e.key === "Escape") {
                if (!$("license-modal").hidden) closeLicenseModal();
                if (!$("prune-modal").hidden) closePruneModal();
              }
            });

            // Prune modal actions
            $("prune-open-btn").addEventListener("click", openPruneModal);
            $("prune-close-btn").addEventListener("click", closePruneModal);
            $("prune-cancel-btn").addEventListener("click", closePruneModal);
            $("prune-modal").addEventListener("click", (e) => {
              if (e.target === $("prune-modal")) closePruneModal();
            });
            $("prune-include-unused-checkbox").addEventListener("change", renderPruneModalContent);
            $("prune-confirm-btn").addEventListener("click", async () => {
              const includeUnusedPacks = $("prune-include-unused-checkbox").checked;
              const btn = $("prune-confirm-btn");
              btn.disabled = true;
              try {
                const res = await api("/v1/packs/prune", {
                  method: "POST",
                  body: { dryRun: false, includeUnusedPacks },
                });
                const payload = res.payload || {};
                const removedCount = Array.isArray(payload.removed) ? payload.removed.length : 0;
                closePruneModal();
                showToast("Reclaimed " + formatBytes(payload.reclaimedBytes || 0) + " from " + removedCount + " model " + (removedCount === 1 ? "version" : "versions") + ".");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
                btn.disabled = false;
              }
            });
            $("license-accept-btn").addEventListener("click", async () => {
              if (!activeLicensePack || !activeLicensePack.resolvedSha256) return;
              const pack = activeLicensePack;
              const version = Array.isArray(pack.versions) && pack.versions.length > 0
                ? pack.versions[pack.versions.length - 1].version
                : null;
              try {
                await api("/v1/packs/" + encodeURIComponent(pack.id) + "/accept", {
                  method: "POST",
                  body: {
                    app: "node",
                    version: version,
                    textSha256: pack.resolvedSha256,
                  },
                });
                closeLicenseModal();
                await api("/v1/packs/" + encodeURIComponent(pack.id) + "/install", { method: "POST", body: {} });
                showToast("Accepted license and started install for " + (pack.displayTitle || pack.title || pack.id) + ".");
                await refreshAll();
              } catch (err) {
                showToast(err.message, true);
              }
            });
          }

          initTheme();
          initRailNav();
          wireEvents();
          refreshAll().catch((err) => showToast(err.message, true));
          pollTimer = window.setInterval(() => {
            if (!document.hidden && $("license-modal").hidden && $("prune-modal").hidden && !routesDirty) {
              refreshAll().catch(() => {});
            }
          }, 3000);
        })();
        """;
}
