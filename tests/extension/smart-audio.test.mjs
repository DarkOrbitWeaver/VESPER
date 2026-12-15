import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../extension/content.js', import.meta.url), 'utf8');
const popup = readFileSync(new URL('../../extension/popup.js', import.meta.url), 'utf8');
const start = source.indexOf('  function setSmartAudio(');
const end = source.indexOf('  function controlledPlayer(', start);

function fixture() {
  const control = { isConnected: true, getBoundingClientRect: () => ({ width: 32, height: 32 }) };
  const player = { tagName: 'AUDIO', isConnected: true, paused: false, ended: false,
    muted: false, volume: 1, readyState: 4, duration: 180, src: 'https://cdn.example/song.mp3' };
  const ctx = vm.createContext({
    smartAudioEnabled: false, smartAudioAnchors: new WeakMap(), audioControls: new WeakMap(),
    smartLinkedAudioControls: new WeakMap(), clearAudioPerches() {},
    audioGesture: { control, page: 'https://example.test/music', at: Date.now(), player: null },
    page: 'https://example.test/music', Date, document: { hidden: false, querySelectorAll: () => [player] },
    protectedVideos: new WeakSet(), playerSource: el => el.src, nativeAudioPlayer: el => el.controls === true,
    butterflyHidden: () => false, advertisementContext: el => el.ad === true,
    renderedPlayerBox: el => !el.hidden, clippedPlayerRect: r => r,
    controlledPlayer: () => null, refreshPlayers() {}, losePlayer() { ctx.lost = true; },
    video: null, pageAddress: () => ctx.page
  });
  const api = vm.runInContext(source.slice(start, end) + '\n({ setSmartAudio, smartAudioAnchor, admitSmartAudio, playerAnchor });', ctx);
  return { player, control, ctx, api };
}

test('smart audio is local and off by default, enabling requires explicit true', () => {
  const { player, ctx, api } = fixture();
  assert.match(source, /let smartAudioEnabled = false/);
  assert.match(popup, /chrome\.storage\.local\.set\(\{ vesperSmartAudio:/);
  assert.equal(api.admitSmartAudio(player), false);
  api.setSmartAudio('true');
  assert.equal(api.admitSmartAudio(player), false);
  api.setSmartAudio(true);
  assert.equal(api.admitSmartAudio(player), true);
  ctx.video = player;
  api.setSmartAudio(false);
  assert.equal(api.playerAnchor(player), null);
  assert.equal(ctx.lost, true);
});

test('late playing audio binds to its trusted gesture, not unrelated preloads', () => {
  const { player, control, ctx, api } = fixture();
  api.setSmartAudio(true);
  player.paused = true;
  assert.equal(api.admitSmartAudio(player), false);
  player.paused = false;
  assert.equal(api.admitSmartAudio(player), true);
  assert.equal(api.playerAnchor(player), control);
  player.src = 'https://cdn.example/next.mp3';
  assert.equal(api.playerAnchor(player), null);
  assert.equal(api.admitSmartAudio(player), false, 'a previous gesture cannot admit the next source');
  assert.equal(api.playerAnchor(player), null);
  ctx.audioGesture = { control, page: ctx.page, at: Date.now(), player: null };
  assert.equal(api.admitSmartAudio(player), true);
  assert.equal(api.playerAnchor(player), control);
  ctx.page += '?other';
  assert.equal(api.playerAnchor(player), null);
});

test('incidental, protected, ambiguous and stale audio is rejected', () => {
  for (const values of [{duration: 2}, {muted: true}, {volume: 0}, {ended: true},
    {readyState: 1}, {mediaKeys: {}}, {ad: true}, {isConnected: false}, {src: ''}]) {
    const { player, api } = fixture();
    api.setSmartAudio(true);
    Object.assign(player, values);
    assert.equal(api.admitSmartAudio(player), false, JSON.stringify(values));
  }
  const { player, control, ctx, api } = fixture();
  api.setSmartAudio(true);
  ctx.document.querySelectorAll = () => [player, { ...player }];
  assert.equal(api.admitSmartAudio(player), false);
  ctx.document.querySelectorAll = () => [player];
  ctx.audioGesture.at -= 6000;
  assert.equal(api.admitSmartAudio(player), false);
  ctx.audioGesture.at = Date.now();
  ctx.protectedVideos.add(player);
  assert.equal(api.admitSmartAudio(player), false);
  ctx.protectedVideos.delete(player);
  control.hidden = true;
  assert.equal(api.admitSmartAudio(player), false);
});

test('existing native and explicitly controlled audio remain available when disabled', () => {
  const { player, control, ctx, api } = fixture();
  player.controls = true;
  assert.equal(api.playerAnchor(player), player);
  player.controls = false;
  ctx.audioControls.set(player, control);
  ctx.controlledPlayer = () => player;
  assert.equal(api.playerAnchor(player), control);
});

function presentationFixture() {
  const player={tagName:'AUDIO',readyState:4,paused:false,ended:false,duration:180,volume:1};
  const page='https://music.example/track/one';
  const metadata=new Map();
  const ctx=vm.createContext({smartAudioEnabled:true,protectedVideos:new WeakSet(),
    advertisementContext:()=>false,document:{
      querySelectorAll:()=>[player],
      querySelector: selector=>({content:metadata.get(selector.match(/"([^"]+)"/)?.[1])})
    },pageAddress:()=>page,VesperPlayerSource:{identity:value=>value||null,http:value=>{
      try{const u=new URL(value);return ['https:','http:'].includes(u.protocol)?u:null;}catch{return null;}
    }},navigator:{mediaSession:{playbackState:'none',metadata:null}}});
  const begin=source.indexOf('  function audioPresentation(');
  const finish=source.indexOf('  function titleForPlayer(',begin);
  return {player,page,metadata,ctx,present:vm.runInContext(source.slice(begin,finish)+'\n audioPresentation;',ctx)};
}

test('audio presentation prefers current standard Media Session artwork without borrowing another player',()=>{
  const {player,page,ctx,present}=presentationFixture();
  ctx.navigator.mediaSession={playbackState:'playing',metadata:{title:'Song One',artwork:[
    {src:'https://img.example/small.png',sizes:'96x96'},
    {src:'https://img.example/cover.png',sizes:'512x512'},
    {src:'https://img.example/unsafe.png?secret=1',sizes:'1024x1024'}]}};
  assert.equal(present(player,page).title,'Song One');
  assert.equal(present(player,page).poster,'https://img.example/cover.png');
  ctx.document.querySelectorAll=()=>[player,{...player}];
  assert.equal(present(player,page),null);
});

test('only an exact music-song page supplies Open Graph title and artwork',()=>{
  const {player,page,metadata,ctx,present}=presentationFixture();
  metadata.set('og:type','music.song');metadata.set('og:url',page);
  metadata.set('og:title','Song Two');metadata.set('og:image','https://img.example/art.jpg');
  assert.equal(present(player,page).poster,'https://img.example/art.jpg');
  assert.equal(present(player,page+'?other'),null);
  metadata.set('og:type','website');
  assert.equal(present(player,page),null);
  metadata.set('og:type','music.song');
  ctx.smartAudioEnabled=false;
  assert.equal(present(player,page),null);
});
