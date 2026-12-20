<script setup lang="ts">
import { ref, watch } from 'vue'
import { api } from '../api'
import { outcomes } from './releaseUi'
import { useProjectTreeReader } from './projectTreeReader'
import { search, taskError, timestamp, type Choice, type Page, type PendingReference } from './tasksApi'
const props=defineProps<{projectId:string}>()
const projectTree=useProjectTreeReader()
const emit=defineEmits<{pick:[item:PendingReference]}>()
type TreeNode=Choice&{parentId:string|null;myRole?:number;isNameOnly?:boolean}
type Version={projectId:string;releaseId:string;component:string;version:string}
type Result={resultId:string|null;kind:string;environment:string;outcome:string;occurredAt:string;isVoided?:boolean;isSuperseded?:boolean}
const projects=ref<TreeNode[]>([]),scope=ref(''),versions=ref<Version[]>([]),version=ref(''),results=ref<Result[]>([]),result=ref('')
const moreVersions=ref<string|null>(null),moreResults=ref<string|null>(null), error=ref(''), busy=ref(false)
let projectSeq=0,versionsSeq=0,resultsSeq=0
watch(()=>props.projectId,async id=>{
  const seq=++projectSeq;projects.value=[];scope.value='';error.value=''
  if(!id)return
  try {
    const useTree=await projectTree.read()
    if(seq!==projectSeq)return
    const tree=useTree()
    const nodes=new Map(tree.nodes.map(n=>[n.id,n]))
    function lineage(start:string){const ids=new Set<string>();let p=nodes.get(start);while(p&&!ids.has(p.id)){ ids.add(p.id);p=p.parentId?nodes.get(p.parentId):undefined }return ids}
    const above=lineage(id)
    projects.value=tree.nodes.filter(p=>!p.isNameOnly&&(p.myRole??1)>0&&(above.has(p.id)||lineage(p.id).has(id)))
    scope.value=projects.value.some(p=>p.id===id)?id:(projects.value[0]?.id??'')
  }catch(e){if(seq===projectSeq)error.value=taskError(e)}
},{immediate:true})
async function versionPage(more=false){
  const seq=++versionsSeq
  if(!more){versions.value=[];version.value='';moreVersions.value=null}
  if(!scope.value)return
  busy.value=true;error.value=''
  try{const p=await api<Page<Version>>('/v1/projects/'+scope.value+'/software-releases'+search({includeDescendants:false,cursor:more?moreVersions.value:null}))
    if(seq===versionsSeq){versions.value=more?[...versions.value,...p.items]:p.items;moreVersions.value=p.nextCursor}}
  catch(e){if(seq===versionsSeq)error.value=taskError(e)}finally{if(seq===versionsSeq)busy.value=false}
}
async function resultPage(more=false){
  const seq=++resultsSeq
  if(!more){results.value=[];result.value='';moreResults.value=null}
  if(!scope.value||!version.value)return
  try{const p=await api<Page<Result>>('/v1/projects/'+scope.value+'/software-releases/'+version.value+'/results'+search({cursor:more?moreResults.value:null}))
    if(seq===resultsSeq){const items=p.items.filter(r=>r.kind==='result'&&r.resultId&&!r.isVoided&&!r.isSuperseded);results.value=more?[...results.value,...items]:items;moreResults.value=p.nextCursor}}
  catch(e){if(seq===resultsSeq)error.value=taskError(e)}
}
watch(scope,()=>void versionPage());watch(version,()=>void resultPage())
function pick(){const v=versions.value.find(v=>v.releaseId===version.value);if(!v)return
  const r=results.value.find(r=>r.resultId===result.value)
  emit('pick',{input:{kind:'release',releaseId:v.releaseId,...(r?.resultId?{resultId:r.resultId}:{})},label:[v.component,v.version,r?.environment,r && (outcomes[r.outcome] || r.outcome)].filter(Boolean).join(' · ')})}
</script>
<template><div class="release-picker"><label>发布所属项目<select v-model="scope"><option v-for="p in projects" :key="p.id" :value="p.id">{{ p.name }}</option></select></label>
<label>软件版本<select v-model="version"><option value="">选择版本</option><option v-for="v in versions" :key="v.releaseId" :value="v.releaseId">{{ v.component }} · {{ v.version }}</option></select></label>
<button v-if="moreVersions" type="button" class="text-button" :disabled="busy" @click="versionPage(true)">更多版本</button>
<label v-if="version">环境发布结果<select v-model="result"><option value="">关联整个版本</option><option v-for="r in results" :key="r.resultId!" :value="r.resultId">{{ r.environment }} · {{ outcomes[r.outcome] || r.outcome }} · {{ timestamp(r.occurredAt) }}</option></select></label>
<button v-if="moreResults" type="button" class="text-button" @click="resultPage(true)">更多结果</button><button type="button" class="secondary-button" :disabled="!version" @click="pick">添加发布关联</button><span v-if="error" role="alert">{{ error }}</span></div></template>
<style scoped>.release-picker,label{display:grid;gap:6px}.release-picker{gap:8px;align-items:end}.release-picker button{justify-self:start}[role=alert]{color:var(--danger)}</style>
