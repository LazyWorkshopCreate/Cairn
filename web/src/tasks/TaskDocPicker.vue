<script setup lang="ts">
import { ref, watch, computed } from 'vue'
import { api, type Workspace } from '../api'
import { requestOptions, taskError, search, type SourceDoc } from './tasksApi'
const props=defineProps<{projectId:string}>()
const emit=defineEmits<{pick:[source:SourceDoc]}>()
type Node={id:string;name:string;kind:number;hasChildren:boolean;currentRevisionId:string|null}
const libraries=ref<Workspace[]>([]),recommended=ref<string[]>([]),workspace=ref(''),trail=ref<{id:string;name:string}[]>([])
const nodes=ref<Node[]>([]),busy=ref(false),error=ref('')
let setupSeq=0,treeSeq=0
watch(()=>props.projectId,async project=>{
  const seq=++setupSeq;treeSeq++;libraries.value=[];recommended.value=[];workspace.value='';trail.value=[];nodes.value=[];error.value=''
  if(!project)return
  try{
    const [all,detail]=await Promise.all([api<{ workspaces: Workspace[] }>('/v1/workspaces',requestOptions),api<{effectiveWorkspaces:{id:string|null;accessible:boolean}[]}>('/v1/projects/'+project,requestOptions)])
    if(seq!==setupSeq)return
    recommended.value=detail.effectiveWorkspaces.filter(w=>w.accessible&&w.id).map(w=>w.id!)
    libraries.value=[...all.workspaces].sort((a,b)=>Number(recommended.value.includes(b.id))-Number(recommended.value.includes(a.id))||a.name.localeCompare(b.name))
    workspace.value=libraries.value[0]?.id??''
  }catch(e){if(seq===setupSeq)error.value=taskError(e)}
},{immediate:true})
const parent=computed(()=>trail.value.at(-1)?.id)
watch(()=>[workspace.value,parent.value],async()=>{
  const seq=++treeSeq;nodes.value=[];busy.value=false
  if(!workspace.value)return
  error.value='';busy.value=true
  try{
    const data=await api<{nodes:Node[]}>('/v1/workspaces/'+workspace.value+'/files/tree'+search({parentId:parent.value}),requestOptions)
    if(seq===treeSeq)nodes.value=data.nodes
  }catch(e){if(seq===treeSeq)error.value=taskError(e)}finally{if(seq===treeSeq)busy.value=false}
},{immediate:true})
</script>
<template><div class="picker"><label>知识库<select v-model="workspace" @change="trail=[]"><option v-for="w in libraries" :key="w.id" :value="w.id">{{ w.name }}{{ recommended.includes(w.id)?' · 项目关联':'' }}</option></select></label>
  <div v-if="trail.length" class="crumb"><button type="button" class="text-button" @click="trail=trail.slice(0,-1)">上一级</button><span>{{ trail.map(n=>n.name).join(' / ') }}</span></div>
  <p v-if="error" role="alert">{{ error }}</p><p v-else-if="busy">正在读取目录…</p><p v-else-if="!nodes.length">没有可选文件</p>
  <ul v-else><li v-for="n in nodes" :key="n.id"><span>{{ n.name }}</span><button v-if="n.hasChildren||n.kind===0" type="button" class="text-button" @click="trail=[...trail,{id:n.id,name:n.name}]">展开</button>
    <button v-if="n.kind!==0&&n.currentRevisionId" type="button" class="text-button" @click="emit('pick',{workspaceId:workspace,nodeId:n.id,name:n.name})">关联</button></li></ul></div></template>
<style scoped>
.picker{display:grid;gap:8px}label{display:grid;gap:4px}ul{padding:0;list-style:none;max-height:220px;overflow:auto;margin:0}.crumb,li{display:flex;align-items:center;gap:8px}li{border-bottom:1px solid var(--line);padding:4px}li>span{flex:1;overflow-wrap:anywhere}[role=alert]{color:var(--danger)}
</style>
