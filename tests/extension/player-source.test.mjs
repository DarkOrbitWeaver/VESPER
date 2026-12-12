// Runs the real player-source.js. Run: node --test tests/extension/player-source.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const context = { URL };
vm.createContext(context);
vm.runInContext(readFileSync(new URL('../../extension/player-source.js', import.meta.url), 'utf8'), context);
const { cardPage, playbackKind, responsePostRecords } = context.VesperPlayerSource;

test('response declarations reject conflicting IDs, duplicate records, bad schemes and refusal records',()=>{
  const url='https://v16-webapp-prime.tiktok.com/video/tos/current/?sig=fixture';
  const id='7712183433530871060', other='7712183433530871061';
  const node=(id,address=url)=>({id,video:{duration:28,playAddr:address}});
  const rows=value=>JSON.parse(JSON.stringify(responsePostRecords(value,'tiktok')));
  assert.deepEqual(rows({itemList:[node(id),node(other,'https://unrelated.example/video.mp4')]}),
    [{identity:'tiktok:'+id,duration:28,urls:[url]}]);
  assert.deepEqual(rows({itemList:[node(id),node(id,url+'-different')]}),[]);
  assert.deepEqual(rows({itemList:[{...node(id),aweme_id:other}]}),[]);
  assert.deepEqual(rows({itemList:[{...node(id),statusCode:10204}]}),[]);
  assert.deepEqual(rows({itemList:[node(Number(id))]}),[]);
  assert.deepEqual(rows({statusCode:10204,itemList:[node(id)]}),[]);
  const ig='https://scontent.cdninstagram.com/movie.mp4';
  const reels=JSON.parse(JSON.stringify(responsePostRecords({data:{shortcode_media:{
    shortcode:'DgY9ukQzYh9',video_duration:28,video_url:ig}}},'instagram')));
  assert.deepEqual(reels,[{identity:'instagram:DgY9ukQzYh9',duration:28,urls:[ig]}]);
});

test('loaded standalone audio in a VIDEO wrapper is classified by metadata, not tag name',()=>{
  assert.equal(playbackKind({tagName:'AUDIO',readyState:0}),'audio');
  assert.equal(playbackKind({tagName:'VIDEO',readyState:1,videoWidth:0,videoHeight:0}),'audio');
  assert.equal(playbackKind({tagName:'VIDEO',readyState:0,videoWidth:0,videoHeight:0}),'video');
  assert.equal(playbackKind({tagName:'VIDEO',readyState:1,videoWidth:1920,videoHeight:1080}),'video');
});

test('a card with one site identity names that post, whatever else it links to', () => {
  const origin = 'https://www.reddit.com';
  assert.equal(cardPage([
    { href: 'https://www.reddit.com/r/videos/' },
    { href: 'https://www.reddit.com/user/someone/' },
    { href: 'https://www.reddit.com/r/videos/comments/abc123/a_title/' },
    { href: 'https://www.youtube.com/watch?v=abcdefghijk' }
  ], origin), 'https://www.reddit.com/r/videos/comments/abc123/a_title/');
});

test('sites with a native adapter are recognised in cards, not only the first four', () => {
  for (const [origin, href] of [
    ['https://www.dailymotion.com', 'https://www.dailymotion.com/video/x8abcde'],
    ['https://vimeo.com', 'https://vimeo.com/123456789'],
    ['https://www.bilibili.com', 'https://www.bilibili.com/video/BV1xx411c7mD'],
    ['https://x.com', 'https://x.com/someone/status/1234567890123'],
    ['https://tube.example', 'https://tube.example/w/9c9de5e8-0a1e-484a']])
    assert.equal(cardPage([{ href: origin + '/' }, { href }], origin), href, href);
});

test('two different posts in one card name neither', () => {
  const origin = 'https://www.youtube.com';
  assert.equal(cardPage([{ href: 'https://www.youtube.com/watch?v=aaaaaaaaaaa' },
    { href: 'https://www.youtube.com/watch?v=bbbbbbbbbbb' }], origin), null);
});

test('the same post linked twice is still one post', () => {
  const origin = 'https://www.youtube.com';
  assert.equal(cardPage([{ href: 'https://www.youtube.com/watch?v=aaaaaaaaaaa' },
    { href: 'https://www.youtube.com/watch?v=aaaaaaaaaaa&t=10s' }], origin), 'https://www.youtube.com/watch?v=aaaaaaaaaaa&t=10s');
});

test('on an unknown site a timestamp link or permalink attribute names the post', () => {
  const origin = 'https://videos.example';
  assert.equal(cardPage([
    { href: 'https://videos.example/users/ana' },
    { href: 'https://videos.example/posts/8841', permalink: true },
    { href: 'https://videos.example/tags/cats' }
  ], origin), 'https://videos.example/posts/8841');
});

test('ordinary links on an unknown site name nothing', () => {
  const origin = 'https://videos.example';
  assert.equal(cardPage([{ href: 'https://videos.example/posts/8841' }, { href: 'https://videos.example/users/ana' }], origin), null);
});

test('two different permalinks, a permalink to the site root, or one on another origin name nothing', () => {
  const origin = 'https://videos.example';
  assert.equal(cardPage([{ href: 'https://videos.example/posts/1', permalink: true },
    { href: 'https://videos.example/posts/2', permalink: true }], origin), null);
  assert.equal(cardPage([{ href: 'https://videos.example/', permalink: true }], origin), null);
  assert.equal(cardPage([{ href: 'https://elsewhere.example/posts/1', permalink: true }], origin), null);
});

test('a generic permalink query can identify another post and must remain ambiguous', () => {
  const origin = 'https://videos.example';
  assert.equal(cardPage([{ href: 'https://videos.example/posts/1', permalink: true },
    { href: 'https://videos.example/posts/1?ref=feed', permalink: true }], origin), null);
});

test('generic query-only identifiers are not collapsed into the wrong post', () => {
  const origin = 'https://videos.example';
  assert.equal(cardPage([{href: origin + '/watch?id=one', permalink:true},
    {href: origin + '/watch?id=two', permalink:true}], origin), null);
});

test('passive format lookup stays off social feeds and embedded previews', () => {
  const { blocksPassiveProbe, identity } = context.VesperPlayerSource;
  for (const page of ['https://www.facebook.com/watch/?v=1234567890', 'https://fb.watch/abc123/',
    'https://x.com/home', 'https://twitter.com/home', 'https://www.instagram.com/', 'https://www.tiktok.com/'])
    assert.equal(blocksPassiveProbe(page), true, page);
  assert.equal(blocksPassiveProbe('https://www.youtube.com/watch?v=EK3tCffac5k'), false);
  assert.notEqual(identity('https://www.youtube.com/'), identity('https://www.youtube.com/watch?v=EK3tCffac5k'));
});

test('a site identity outranks a generic permalink, and malformed input is ignored', () => {
  const origin = 'https://www.dailymotion.com';
  assert.equal(cardPage([{ href: 'https://www.dailymotion.com/about', permalink: true },
    { href: 'https://www.dailymotion.com/video/x8abcde' }, { href: 'javascript:void(0)' }, null, { href: 42 }], origin),
  'https://www.dailymotion.com/video/x8abcde');
  assert.equal(cardPage(undefined, origin), null);
});

test('TikTok browser state yields only the selected post’s legitimate media declarations', () => {
  const id='7712183433530871060', page='https://www.tiktok.com/@fixture/video/'+id;
  const url='https://v16-webapp-prime.tiktok.com/video/tos/exact/?sig=one';
  const mirror='https://v16.tiktokcdn.com/video/mirror?sig=two';
  const item={id,video:{duration:15,playAddr:[{src:url},{src:'https://evil.test/movie.mp4'}],
    bitrateInfo:[{CodecType:'h264',PlayAddr:{UrlList:[mirror]}},
      {CodecType:'bytevc2',PlayAddr:{UrlList:['https://v16.tiktokcdn.com/vvc']}}]}};
  const script=(value,statusCode=0)=>JSON.stringify({__DEFAULT_SCOPE__:{'webapp.video-detail':{statusCode,itemInfo:{itemStruct:value}}}});
  const read=(value,status)=>name=>name==='__UNIVERSAL_DATA_FOR_REHYDRATION__'?script(value,status):null;
  const parse=context.VesperPlayerSource.tiktokPostMedia;
  assert.deepEqual([...parse(page,read(item),15.1)],[url,mirror]);
  assert.deepEqual([...parse(page,read({...item,id:'7712183433530871061'}),15.1)],[]);
  assert.deepEqual([...parse(page,read(item),2.07)],[]);
  assert.deepEqual([...parse(page,read(item,10216),15.1)],[]);
  assert.deepEqual([...parse(page,read({...item,imagePost:{}}),15.1)],[]);
  assert.deepEqual([...parse(page,name=>name==='SIGI_STATE'?JSON.stringify({ItemModule:{[id]:item,other:{...item,id:'other'}}}):null,15.1)],[url,mirror]);
  const persisted={...item,video:{duration:15,playAddr:{url_list:[{url:url.replace('https:','')}]},
    downloadAddr:{src:mirror}}};
  assert.deepEqual([...parse(page,name=>name==='sigi-persisted-data'?JSON.stringify({ItemModule:{[id]:persisted}}):null,15.1)],[url,mirror]);
  assert.deepEqual([...parse(page,name=>name==='sigi-persisted-data'?JSON.stringify({ItemModule:{[id]:{...persisted,id:'other'}}}):null,15.1)],[]);
  const feed=items=>name=>name==='__UNIVERSAL_DATA_FOR_REHYDRATION__'?JSON.stringify({__DEFAULT_SCOPE__:{'webapp.recommend':{itemList:items}}}):null;
  assert.deepEqual([...parse(page,feed([{...item,id:'neighbor'},item]),15.1)],[url,mirror]);
  assert.deepEqual([...parse(page,feed([{...item,id:'neighbor'}]),15.1)],[]);
  assert.deepEqual([...parse(page,feed([item,{...item,video:{duration:15,playAddr:mirror}}]),15.1)],[]);
  assert.deepEqual([...parse(page,feed([{...item,id:Number(id)}]),15.1)],[]);
  assert.deepEqual([...parse(page,read(item,'0'),15.1)],[url,mirror]);
});

test('reverse post identity requires one exact current resource, never duration or a normalized URL',()=>{
  const match=context.VesperPlayerSource.postIdentityForPlayback;
  const url='https://v16-webapp-prime.tiktok.com/video/tos/current/?sig=fixture';
  const a={identity:'tiktok:7712183433530871060',duration:28,urls:[url]};
  const b={identity:'tiktok:7712183433530871061',duration:28,urls:[url+'-other']};
  assert.equal(match([a,b],[url],28,'tiktok'),a.identity);
  assert.equal(match([a,b],[url+'-other'],28,'tiktok'),b.identity);
  assert.equal(match([a,b],[],28,'tiktok'),null);
  assert.equal(match([a,b],[url.split('?')[0]],28,'tiktok'),null);
  assert.equal(match([a,b],[url],44,'tiktok'),null);
  assert.equal(match([a,b],[url,url+'-other'],28,'tiktok'),null);
  assert.equal(match([a,{...b,urls:[url]}],[url],28,'tiktok'),null);
  assert.equal(match([a],[url],28,'instagram'),null);
});
