module.exports = function fixture(requestedModel, fixtureText) {
  const item = { id: 'msg_awa_fixture', type: 'message', role: 'assistant', status: 'completed',
    content: [{ type: 'output_text', annotations: [], text: fixtureText }] };
  const response = { id: 'resp_awa_fixture', object: 'response', created_at: 1700000000, model: requestedModel ?? 'fixture',
    status: 'completed', output: [item], usage: { input_tokens: 1, output_tokens: 1, total_tokens: 2,
      input_tokens_details: { cached_tokens: 0 }, output_tokens_details: { reasoning_tokens: 0 } } };
  return [
    ['response.created', { response: { ...response, output: [], status: 'in_progress', usage: null } }],
    ['response.output_item.added', { output_index: 0, item: { ...item, content: [], status: 'in_progress' } }],
    ['response.content_part.added', { item_id: item.id, output_index: 0, content_index: 0, part: { ...item.content[0], text: '' } }],
    ['response.output_text.delta', { item_id: item.id, output_index: 0, content_index: 0, delta: fixtureText }],
    ['response.output_text.done', { item_id: item.id, output_index: 0, content_index: 0, text: fixtureText }],
    ['response.content_part.done', { item_id: item.id, output_index: 0, content_index: 0, part: item.content[0] }],
    ['response.output_item.done', { output_index: 0, item }],
    ['response.completed', { response }],
  ].map(([type, value], sequence_number) => `event: ${type}\ndata: ${JSON.stringify({ type, sequence_number, ...value })}\n\n`).join('');
};
