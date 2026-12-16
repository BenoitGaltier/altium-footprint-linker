import {createPreview} from './preview.mjs';

const $ = id => document.getElementById(id);
const key = new URLSearchParams(location.hash.slice(1)).get('session') ?? sessionStorage.getItem('linkerSession');
if (key) sessionStorage.setItem('linkerSession', key);
history.replaceState(null, '', location.pathname);
const labels = {
  ready:'Prêt', unmatched:'Sans correspondance', ambiguousDescription:'Description ambiguë',
  parameterConflict:'AUS_ID en conflit', revisionParameterEmpty:'AUS_ID vide dans la révision',
  componentChanged:'Composant modifié depuis le scan', detailsUnavailable:'Détails indisponibles',
  noChange:'Aucune modification disponible', definitionMissing:'Item_ID sans définition',
  ambiguousDefinition:'Item_ID ambigu', noFootprints:'Aucune empreinte dans les colonnes 1–3',
  alreadyLinked:'Déjà associée', fileNotFound:'PcbLib introuvable', ambiguousFile:'Plusieurs PcbLib différents',
  destinationNotFound:'Dossier Altium introuvable', destinationAmbiguous:'Dossier Altium ambigu',
  destinationChanged:'Dossier Altium modifié', fileChanged:'Fichier modifié depuis le scan',
  connectFirst:'Connectez le workspace Global.', invalidToken:'Saisissez un token API valide.',
  invalidEndpoint:'Saisissez une adresse HTTPS de workspace Altium.', savedTokenMismatch:'Le token enregistré appartient à une autre adresse.',
  apiAuth:'Accès Altium refusé. Vérifiez le token et ses permissions.', apiNetwork:'La connexion à Altium a échoué.',
  apiGraphql:'Altium a refusé la requête.', apiMutationRejected:'Altium a refusé la modification.',
  apiFormat:'Réponse Altium inattendue.', apiTimeout:'Altium n’a pas répondu dans le délai.',
  directoryMissing:'Dossier source introuvable.', australianResourcesMissing:'Sous-dossier anz_altium_resources introuvable.',
  australianWorkbookHeaders:'Colonnes attendues manquantes ou présentes dans plusieurs feuilles.',
  australianWorkbookUnreadable:'Classeur introuvable ou illisible.', australianEmptyWorkbook:'Un classeur ne contient aucune donnée exploitable.',
  analysisFailed:'Le scan a échoué.', partialPlan:'Inventaire Global incomplet. Relancez le scan avant l’import.',
  planExpired:'Ce rapport a expiré. Relancez le scan.', invalidSelection:'La sélection contient des lignes indisponibles.',
  persistenceRequired:'Le journal local est requis pour l’import.', creationOutcomeUnknown:'Création de l’empreinte à vérifier',
  linkOutcomeUnknown:'Association à vérifier', parameterOutcomeUnknown:'Écriture AUS_ID à vérifier',
  verificationFailed:'Résultat à vérifier dans Altium', recoveryMismatch:'La vérification Altium ne correspond pas à la déclaration.',
  operationInterrupted:'Traitement interrompu', importFailed:'Échec de l’import',
  completed:'Terminé', partial:'Partiel', unknown:'À vérifier', failed:'Échec',
  updated:'ajouté', present:'déjà présent', pending:'en attente', imported:'associée',
  settingAusId:'AUS_ID', creating:'Création', adding:'Association'
};
const label = code => labels[code] ?? code ?? 'Erreur inconnue';
const phases = {starting:'Démarrage', indexing:'Lecture des classeurs et indexation des empreintes', listing:'Inventaire Global',
  verifying:'Vérification de l’inventaire', matching:'Rapprochement et vérification des composants', importing:'Mise à jour des composants', finished:'Terminé'};
const pageSize = 25;
const number = new Intl.NumberFormat('fr-FR');
let connected = false, busy = false, running = null, plan = null, exportPlan = null, outcome = null, page = 0;
const selected = new Set();

function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
}
function notice(text, error = false) {
  $('notice').textContent = text;
  $('notice').classList.toggle('error', error);
  $('notice').hidden = !text;
}
async function api(path, method = 'GET', body) {
  const headers = {'X-Linker-Session': key ?? ''};
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const response = await fetch('/api/' + path, {method, headers, body: body === undefined ? undefined : JSON.stringify(body)});
  if (response.status === 403) throw Error('Ouvrez l’adresse complète affichée par l’exécutable.');
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw Error(label(data.error) + (data.detail ? ' (' + data.detail + ')' : ''));
  return data;
}
const preview = createPreview((_, method, body) => api('australian/preview', method, body));

function controls() {
  for (const id of ['connect','endpoint','token','directory','browse','fallback','journalEntry','recoveryValue']) $(id).disabled = busy;
  $('scan').disabled = busy || !connected || !$('directory').value.trim();
  $('apply').disabled = busy || !plan || plan.warnings.length > 0 || !selected.size;
  $('cancel').disabled = !running;
  $('progressBox').hidden = !running;
}
async function action(work) {
  if (busy) return;
  busy = true;
  controls();
  notice('');
  try { await work(); }
  catch (error) { notice(error.message, true); }
  finally { busy = false; running = null; renderRows(); controls(); }
}

function searchKey(text) { return text.normalize('NFC').toLocaleLowerCase('fr-FR'); }
function visibleRows() {
  if (!exportPlan) return [];
  const query = searchKey($('search').value.trim());
  const filter = $('filter').value;
  return exportPlan.rows.filter(row => {
    const issue = row.status !== 'unmatched' && (!['ready','noChange'].includes(row.status) ||
      row.definitionIssue || row.footprints.some(f => f.status === 'blocked'));
    if (filter === 'issues' && !issue) return false;
    if (filter === 'selected' && !selected.has(row.component.id)) return false;
    if (!['all','issues','selected'].includes(filter) && filter !== row.status) return false;
    if (!query) return true;
    return searchKey([row.component.name, row.component.description, row.component.category?.path,
      row.component.id, row.ausId, ...row.items, ...row.footprints.map(f => f.csv.footprint)].join(' ')).includes(query);
  });
}
function canSelect(row) { return !!plan && !plan.warnings.length && row.selectable; }
function makeRow(row) {
  const tr = element('tr');
  const id = row.component.id;
  const checkbox = element('input');
  checkbox.type = 'checkbox';
  checkbox.checked = selected.has(id);
  checkbox.disabled = busy || !canSelect(row);
  checkbox.setAttribute('aria-label', 'Sélectionner ' + row.component.name);
  tr.classList.toggle('selected', checkbox.checked);
  checkbox.addEventListener('change', () => {
    if (checkbox.checked) selected.add(id); else selected.delete(id);
    tr.classList.toggle('selected', checkbox.checked);
    if ($('filter').value === 'selected') renderRows();
    else updateSelection();
    controls();
  });
  const pick = element('td'); pick.append(checkbox);
  const component = element('td');
  component.append(element('strong', row.component.name), element('small', row.component.description || 'Description vide'));
  if (row.component.category?.path) component.append(element('small', row.component.category.path));
  const item = element('td', row.items.join(' / ') || '—');
  if (row.item) item.append(element('small', row.setAusId ? 'AUS_ID → ' + row.item : 'AUS_ID actuel  ' + (row.ausId || '—')));
  const footprints = element('td');
  const list = element('ul', undefined, 'footprint-list');
  for (const f of row.footprints) {
    const li = element('li');
    if (f.file && plan) {
      const button = element('button', f.csv.footprint, 'quiet');
      button.type = 'button';
      button.setAttribute('aria-label', 'Prévisualiser ' + f.csv.footprint);
      button.addEventListener('click', () => preview.open(plan.id, f.id));
      li.append(button);
    } else li.append(element('span', f.csv.footprint + ' '));
    li.append(element('span', f.reason ? label(f.reason) : f.status === 'ready' ? 'À ajouter' : label(f.status), 'footprint-state'));
    if (f.status === 'ready' && f.destination) li.append(element('small', f.destination.path));
    list.append(li);
  }
  footprints.append(row.footprints.length ? list : element('span', row.definitionIssue ? label(row.definitionIssue) : '—'));
  const state = element('td');
  state.append(element('span', label(row.status), 'status ' + (row.status === 'ready' ? 'imported' : row.status === 'unmatched' ? '' : 'blocked')));
  if (row.component.detailError) state.append(element('small', label(row.component.detailError)));
  tr.append(pick, component, item, footprints, state);
  return tr;
}
function updateSelection(pageRows = visibleRows().slice(page * pageSize, (page + 1) * pageSize)) {
  const eligible = pageRows.filter(canSelect);
  $('togglePage').disabled = busy || eligible.length === 0;
  $('togglePage').textContent = eligible.length && eligible.every(r => selected.has(r.component.id)) ? 'Désélectionner la page' : 'Sélectionner la page';
  $('selection').textContent = number.format(selected.size) + (selected.size === 1 ? ' composant sélectionné' : ' composants sélectionnés');
}
function renderRows() {
  if (!exportPlan) return;
  const rows = visibleRows();
  const last = Math.max(0, Math.ceil(rows.length / pageSize) - 1);
  page = Math.min(page, last);
  const pageRows = rows.slice(page * pageSize, (page + 1) * pageSize);
  if (pageRows.length) $('rows').replaceChildren(...pageRows.map(makeRow));
  else {
    const cell = element('td', 'Aucun composant pour ces critères.');
    cell.colSpan = 5;
    const row = element('tr'); row.append(cell);
    $('rows').replaceChildren(row);
  }
  $('paging').textContent = rows.length ? number.format(page * pageSize + 1) + '–' +
    number.format(page * pageSize + pageRows.length) + ' sur ' + number.format(rows.length) : '0 composant';
  $('previous').disabled = page === 0;
  $('next').disabled = page >= last;
  updateSelection(pageRows);
}
function displayPlan(value) {
  plan = exportPlan = value;
  outcome = null;
  selected.clear();
  page = 0;
  $('filter').value = 'all';
  $('search').value = '';
  $('outcome').hidden = true;
  $('results').hidden = false;
  $('sourceCounts').textContent = number.format(value.supplierRows) + ' lignes fournisseur · ' + number.format(value.definitionRows) + ' définitions australiennes';
  const metrics = [['Composants Global', value.rows.length], ['Correspondances uniques', value.rows.filter(r => r.item).length],
    ['Prêts à importer', value.rows.filter(r => r.selectable).length], ['Empreintes à ajouter', value.rows.reduce((sum,r) =>
      sum + (r.selectable ? r.footprints.filter(f => f.status === 'ready').length : 0), 0)]];
  $('metrics').replaceChildren(...metrics.map(([title,count]) => {
    const cell = element('div'); cell.append(element('dt', title), element('dd', number.format(count))); return cell;
  }));
  $('inventoryWarning').hidden = !value.warnings.length;
  $('inventoryWarning').textContent = label('partialPlan') + ' ' + value.warnings.join(', ');
  $('libraryWarnings').hidden = !value.libraryWarnings.length;
  $('libraryWarningCount').textContent = number.format(value.libraryWarnings.length) + ' bibliothèques illisibles';
  $('libraryWarningList').replaceChildren(...value.libraryWarnings.map(w => element('li', w)));
  renderRows();
}

function showOutcome(data) {
  outcome = data;
  plan = null;
  selected.clear();
  if ($('filter').value === 'selected') $('filter').value = 'all';
  $('outcome').hidden = false;
  const completed = data.results.filter(r => r.status === 'completed').length;
  $('outcomeSummary').textContent = completed + ' composant(s) terminé(s) sur ' + data.requested + '. ' +
    (data.cancelled ? 'Traitement arrêté entre deux composants. ' : '') + 'Relancez le scan pour actualiser le tableau.';
  const sourceRows = new Map((exportPlan?.rows ?? []).map(row => [row.component.id, row]));
  $('outcomeRows').replaceChildren(...data.results.map(result => {
    const row = sourceRows.get(result.componentId);
    const li = element('li');
    const text = label(result.status) + ' · AUS_ID ' + result.item + ' ' + label(result.parameter) +
      (result.error ? ' · ' + label(result.error) : '');
    li.append(element('strong', row?.component.name ?? result.componentId), element('span', ' · ' + text));
    for (const f of result.footprints) {
      const name = row?.footprints.find(v => v.id === f.rowId)?.csv.footprint ?? f.footprintId ?? f.rowId;
      li.append(element('div', name + ' · ' + label(f.error ?? f.status)));
    }
    return li;
  }));
  $('outcome').scrollIntoView({block:'nearest'});
  renderRows();
}

async function poll(job) {
  running = job.id;
  controls();
  let current = job;
  while (current.status === 'running') {
    $('phase').textContent = (phases[current.phase] ?? current.phase) + (current.total ? ' · ' + current.loaded + ' / ' + current.total : '');
    if (current.total) { $('progress').max = current.total; $('progress').value = current.loaded; }
    else $('progress').removeAttribute('value');
    await new Promise(resolve => setTimeout(resolve, 450));
    current = await api('jobs/' + running);
  }
  running = null;
  if (current.status === 'cancelled') { notice('Scan arrêté.'); return; }
  if (current.status !== 'completed') throw Error(label(current.error) + (current.errorDetail ? ' (' + current.errorDetail + ')' : ''));
  if (current.kind === 'australianScan') displayPlan(current.result);
  if (current.kind === 'australianApply') showOutcome(current.result);
}
async function options() {
  const data = await api('australian/options');
  if (!$('directory').value) $('directory').value = data.directory;
  const current = $('fallback').value;
  $('fallback').replaceChildren(new Option('Déduire le dossier du composant', ''),
    ...data.folders.map(folder => new Option(folder.path, folder.id)));
  if (data.folders.some(folder => folder.id === current)) $('fallback').value = current;
}
async function refresh() {
  const state = await api('session');
  connected = state.connected;
  if (!$('endpoint').value && state.connection) $('endpoint').value = state.connection.endpoint;
  $('token').placeholder = state.hasSavedToken ? 'Token enregistré pour cette adresse' : 'Token du workspace Global';
  $('connectionState').textContent = connected ? 'Connecté' : 'À connecter';
  $('connectionState').classList.toggle('connected', connected);
  const journal = state.journal.filter(j => j.endpoint === state.connection?.endpoint && ['settingAusId','creating','adding'].includes(j.stage));
  $('recoveryPanel').hidden = !journal.length;
  $('journalEntry').replaceChildren(...journal.map(entry => new Option(label(entry.stage) + ' · ' + entry.name +
    (entry.componentId ? ' · ' + entry.componentId : ''), entry.key)));
  return state;
}
$('connection').addEventListener('submit', event => {
  event.preventDefault();
  action(async () => {
    const token = $('token').value;
    $('token').value = '';
    await api('connect', 'POST', {name:'Global', endpoint:$('endpoint').value, token});
    plan = exportPlan = outcome = null; selected.clear();
    $('results').hidden = $('outcome').hidden = true;
    await refresh();
    await options();
    notice('Workspace connecté. Vous pouvez lancer le scan.');
  });
});
$('browse').addEventListener('click', () => action(async () => {
  const picked = await api('directory/pick', 'POST', {directory:$('directory').value});
  if (!picked.cancelled) $('directory').value = picked.directory;
}));
$('directory').addEventListener('input', controls);
$('source').addEventListener('submit', event => {
  event.preventDefault();
  action(async () => {
    const job = await api('australian/scan', 'POST', {directory:$('directory').value, fallbackFolderId:$('fallback').value || null});
    plan = exportPlan = outcome = null;
    selected.clear();
    $('results').hidden = $('outcome').hidden = true;
    await poll(job);
  });
});
$('cancel').addEventListener('click', async () => {
  if (!running) return;
  try { await api('jobs/' + running + '/cancel', 'POST', {}); }
  catch (error) { notice(error.message, true); }
});
for (const id of ['search','filter']) $(id).addEventListener('input', () => { page = 0; renderRows(); });
$('previous').addEventListener('click', () => { page--; renderRows(); });
$('next').addEventListener('click', () => { page++; renderRows(); });
$('togglePage').addEventListener('click', () => {
  const eligible = visibleRows().slice(page * pageSize, (page + 1) * pageSize).filter(canSelect);
  const remove = eligible.every(row => selected.has(row.component.id));
  for (const row of eligible) {
    if (remove) selected.delete(row.component.id); else selected.add(row.component.id);
  }
  renderRows();
  controls();
});
$('apply').addEventListener('click', () => {
  const rows = plan.rows.filter(r => selected.has(r.component.id));
  const parameters = rows.filter(r => r.setAusId).length;
  const footprints = rows.reduce((count,row) => count + row.footprints.filter(f => f.status === 'ready').length, 0);
  $('confirmText').textContent = new URL(plan.endpoint).hostname + ' · ' + rows.length + ' composant(s) sélectionné(s)';
  $('confirmChanges').textContent = parameters + ' champ(s) AUS_ID à renseigner · ' + footprints + ' association(s) d’empreinte à ajouter';
  $('confirm').showModal();
});
$('dismiss').addEventListener('click', () => $('confirm').close());
$('confirmApply').addEventListener('click', () => {
  $('confirm').close();
  action(async () => {
    await poll(await api('australian/apply', 'POST', {planId:plan.id, componentIds:[...selected]}));
    await refresh();
  });
});
$('export').addEventListener('click', () => {
  const url = URL.createObjectURL(new Blob([JSON.stringify({scan:exportPlan, import:outcome}, null, 2)], {type:'application/json'}));
  const link = element('a'); link.href = url; link.download = 'Import-Australie-rapport.json'; link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
});
$('recovery').addEventListener('submit', event => {
  event.preventDefault();
  action(async () => {
    await api('recover', 'POST', {key:$('journalEntry').value, footprintId:$('recoveryValue').value.trim()});
    plan = null; selected.clear();
    $('recoveryValue').value = '';
    await refresh();
    notice('Vérification enregistrée. Relancez le scan.');
  });
});
$('quit').addEventListener('click', async () => {
  if (running) { notice('Arrêtez le traitement en cours avant de quitter.'); return; }
  try {
    await api('quit','POST',{});
    busy = true; controls(); renderRows();
    notice('Application arrêtée. Vous pouvez fermer cet onglet.');
  } catch (error) { notice(error.message, true); }
});

action(async () => {
  const state = await refresh();
  await options();
  if (state.job?.kind.startsWith('australian')) {
    if (state.job.status === 'running' || (state.job.status === 'completed' && connected)) await poll(state.job);
  }
});
